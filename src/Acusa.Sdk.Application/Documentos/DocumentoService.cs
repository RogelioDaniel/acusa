using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Sesion;

namespace Acusa.Sdk.Application.Documentos;

/// <summary>Casos de uso de documentos. No conoce el SDK: depende solo de <see cref="IDocumentoGateway"/>.</summary>
public sealed class DocumentoService(
    IDocumentoGateway gateway,
    ISesionSdk sesion,
    PoliticaEscritura politica,
    IProveedorClaveCertificado? certificado = null)
{
    private const int CertificadoNoValidado = 160401;
    private const int FaltaContrasenaParaCancelar = 130229;

    /// <summary>
    /// Timbra un documento que ya existe. Antes de llamar al SDK comprueba que el timbrado esté habilitado,
    /// que el documento no esté cancelado ni timbrado ya (no se timbra dos veces) y que el worker
    /// tenga la contraseña del certificado.
    /// </summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoDocumento> EmitirAsync(ReferenciaDocumento referencia, CancellationToken ct)
    {
        var motivo = politica.ValidarTimbrado();
        if (motivo is not null)
        {
            return Invalido(motivo);
        }

        referencia = Normalizar(referencia);
        motivo = PoliticaEscritura.ValidarReferencia(referencia);
        if (motivo is not null)
        {
            return Invalido(motivo);
        }

        ExigirSesion();
        var documento = await LocalizarAsync(referencia, ct);
        if (documento is null)
        {
            return NoEncontrado(referencia);
        }

        if (documento.Cancelado)
        {
            return Invalido("El documento está cancelado y no se puede timbrar.");
        }

        if (!string.IsNullOrWhiteSpace(documento.Uuid))
        {
            return Invalido($"El documento ya está timbrado (UUID {documento.Uuid}). No se timbra dos veces.", documento);
        }

        var empresa = EmpresaAbierta();
        var clave = certificado?.ObtenerClave(empresa);
        var enComercial = certificado?.ContrasenaGuardadaEnComercial == true;
        if (string.IsNullOrEmpty(clave) && !enComercial)
        {
            return Invalido($"Falta la contraseña del certificado de {empresa}. Guárdela en la aplicación Acusa Worker; no se envía en la orden.");
        }

        var resultado = await gateway.EmitirAsync(documento, clave ?? string.Empty, ct);
        if (resultado.CodigoSdk != CertificadoNoValidado)
        {
            return resultado;
        }

        return resultado with
        {
            Mensaje = $"{resultado.Mensaje?.TrimEnd('.')}. Revise en la aplicación Acusa Worker la contraseña del certificado de {empresa}.",
        };
    }

    private string EmpresaAbierta() => Path.GetFileName((sesion.Estado.Empresa ?? string.Empty).TrimEnd('\\', '/'));

    /// <summary>
    /// Cancela un documento. Si está timbrado exige el motivo del SAT; si es un borrador sin timbrar lo cancela
    /// solo en CONTPAQi.
    /// </summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoDocumento> CancelarAsync(ReferenciaDocumento referencia, string? motivoSat, string? uuidSustituto, CancellationToken ct)
    {
        var motivo = politica.ValidarTimbrado();
        if (motivo is not null)
        {
            return Invalido(motivo);
        }

        referencia = Normalizar(referencia);
        motivo = PoliticaEscritura.ValidarReferencia(referencia);
        if (motivo is not null)
        {
            return Invalido(motivo);
        }

        ExigirSesion();
        var documento = await LocalizarAsync(referencia, ct);
        if (documento is null)
        {
            return NoEncontrado(referencia);
        }

        if (documento.Cancelado)
        {
            return Invalido("El documento ya está cancelado.", documento);
        }

        motivoSat = (motivoSat ?? string.Empty).Trim();
        uuidSustituto = string.IsNullOrWhiteSpace(uuidSustituto) ? null : uuidSustituto.Trim().ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(documento.Uuid))
        {
            motivo = PoliticaEscritura.ValidarMotivoCancelacion(motivoSat, uuidSustituto);
            if (motivo is not null)
            {
                return Invalido(motivo);
            }

            var empresa = EmpresaAbierta();
            var cancelacion = await gateway.CancelarAsync(documento, motivoSat, uuidSustituto, certificado?.ObtenerClave(empresa), ct);
            if (cancelacion.CodigoSdk != FaltaContrasenaParaCancelar)
            {
                return cancelacion;
            }

            return cancelacion with
            {
                Mensaje = $"{cancelacion.Mensaje?.TrimEnd('.')}. Guarde en la aplicación Acusa Worker la contraseña del certificado de {empresa}.",
            };
        }

        return await gateway.CancelarAsync(documento, null, null, null, ct);
    }

    /// <summary>
    /// Entrega el XML y/o el PDF de un documento ya timbrado. Es una consulta: no pide los interruptores de escritura,
    /// porque no cambia nada fiscal (solo deja archivos en el equipo del worker).
    /// </summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoArchivos> ObtenerArchivosAsync(ReferenciaDocumento referencia, FormatoArchivo formato, bool incluirContenido, CancellationToken ct)
    {
        referencia = Normalizar(referencia);
        var motivo = PoliticaEscritura.ValidarReferencia(referencia);
        if (motivo is not null)
        {
            return new ResultadoArchivos(TipoResultadoDocumento.Invalido, Mensaje: motivo);
        }

        ExigirSesion();
        var documento = await LocalizarAsync(referencia, ct);
        if (documento is null)
        {
            return new ResultadoArchivos(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {referencia}.");
        }

        if (string.IsNullOrWhiteSpace(documento.Uuid))
        {
            return new ResultadoArchivos(TipoResultadoDocumento.Invalido, documento, Mensaje: "El documento no está timbrado: todavía no tiene XML ni PDF de CFDI.");
        }

        return await gateway.EntregarArchivosAsync(documento, formato, incluirContenido, ct);
    }

    private static ReferenciaDocumento Normalizar(ReferenciaDocumento r) =>
        r with
        {
            Concepto = (r.Concepto ?? string.Empty).Trim().ToUpperInvariant(),
            Serie = (r.Serie ?? string.Empty).Trim().ToUpperInvariant(),
        };

    private Task<Documento?> LocalizarAsync(ReferenciaDocumento r, CancellationToken ct) =>
        r.Id is { } id
            ? gateway.BuscarPorIdAsync(id, ct)
            : gateway.BuscarAsync(r.Concepto, r.Serie ?? string.Empty, r.Folio, ct);

    private static ResultadoDocumento Invalido(string mensaje, Documento? documento = null) =>
        new(TipoResultadoDocumento.Invalido, documento, mensaje);

    private static ResultadoDocumento NoEncontrado(ReferenciaDocumento r) =>
        new(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {r}.");

    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public Task<Documento?> ObtenerAsync(string concepto, string? serie, long folio, CancellationToken ct)
    {
        ExigirSesion();
        return gateway.BuscarAsync((concepto ?? string.Empty).Trim().ToUpperInvariant(), (serie ?? string.Empty).Trim().ToUpperInvariant(), folio, ct);
    }

    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public Task<Documento?> ObtenerPorIdAsync(int id, CancellationToken ct)
    {
        ExigirSesion();
        return gateway.BuscarPorIdAsync(id, ct);
    }

    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoCrearDocumento> CrearAsync(NuevoDocumento solicitud, CancellationToken ct)
    {
        var documento = new NuevoDocumento(
            (solicitud.Concepto ?? string.Empty).Trim().ToUpperInvariant(),
            (solicitud.Serie ?? string.Empty).Trim().ToUpperInvariant(),
            PoliticaEscritura.NormalizarCodigo(solicitud.ClienteCodigo),
            (solicitud.Referencia ?? string.Empty).Trim().ToUpperInvariant(),
            (solicitud.Partidas ?? []).Select(Normalizada).ToList(),
            solicitud.Fecha,
            string.IsNullOrWhiteSpace(solicitud.FormaPago) ? null : solicitud.FormaPago.Trim(),
            string.IsNullOrWhiteSpace(solicitud.UsoCfdi) ? null : solicitud.UsoCfdi.Trim().ToUpperInvariant(),
            solicitud.IdDireccionEnvio,
            solicitud.IdMoneda,
            solicitud.TipoCambio,
            MetodosPago.Normalizar(solicitud.MetodoPago),
            solicitud.Relacion?.Normalizada());

        var motivo = politica.Validar(documento);
        if (motivo is not null)
        {
            return new ResultadoCrearDocumento(TipoResultadoCrear.Invalido, Mensaje: motivo);
        }

        ExigirSesion();
        return await gateway.CrearAsync(documento, ct);
    }

    private static NuevaPartida Normalizada(NuevaPartida partida) =>
        partida with
        {
            ProductoCodigo = PoliticaEscritura.NormalizarCodigo(partida.ProductoCodigo),
            Almacen = TextoLimpio(partida.Almacen)?.ToUpperInvariant(),
            Observaciones = TextoLimpio(partida.Observaciones),
        };

    private static string? TextoLimpio(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return null;
        }

        return texto.Trim();
    }

    /// <summary>
    /// Movimientos de una factura. Es una consulta: no pide los interruptores de escritura.
    /// </summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoMovimientos> ListarMovimientosAsync(ReferenciaDocumento referencia, CancellationToken ct)
    {
        referencia = Normalizar(referencia);
        var motivo = PoliticaEscritura.ValidarReferencia(referencia);
        if (motivo is not null)
        {
            return new ResultadoMovimientos(TipoResultadoDocumento.Invalido, Mensaje: motivo);
        }

        ExigirSesion();
        var documento = await LocalizarAsync(referencia, ct);
        if (documento is null)
        {
            return new ResultadoMovimientos(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {referencia}.");
        }

        var movimientos = await gateway.ListarMovimientosAsync(documento, ct);
        return new ResultadoMovimientos(TipoResultadoDocumento.Hecho, documento, movimientos);
    }

    /// <summary>
    /// Agrega un movimiento a una factura sin timbrar, con las mismas reglas que una partida al crearla, y regresa la factura con
    /// sus totales recalculados.
    /// </summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoEdicion> AgregarMovimientoAsync(ReferenciaDocumento referencia, NuevaPartida solicitud, CancellationToken ct)
    {
        var movimiento = Normalizada(solicitud);
        var motivo = politica.Validar(movimiento);
        if (motivo is not null)
        {
            return EdicionInvalida(motivo);
        }

        var (documento, rechazo) = await FacturaEditableAsync(referencia, AccionModificar, ct);
        if (documento is null)
        {
            return rechazo!;
        }

        var resultado = await gateway.AgregarMovimientoAsync(documento, movimiento, ct);
        return await ConTotalesAsync(resultado, documento, ct);
    }

    /// <summary>Cambia un movimiento de una factura sin timbrar y regresa la factura con sus totales recalculados.</summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoEdicion> ActualizarMovimientoAsync(ReferenciaDocumento referencia, int idMovimiento, CambiosMovimiento solicitud, CancellationToken ct)
    {
        var cambios = solicitud with { Observaciones = TextoLimpio(solicitud.Observaciones) };
        var motivo = politica.Validar(cambios) ?? ValidarIdMovimiento(idMovimiento);
        if (motivo is not null)
        {
            return EdicionInvalida(motivo);
        }

        var (documento, rechazo) = await FacturaEditableAsync(referencia, AccionModificar, ct);
        if (documento is null)
        {
            return rechazo!;
        }

        var resultado = await gateway.ActualizarMovimientoAsync(documento, idMovimiento, cambios, ct);
        return await ConTotalesAsync(resultado, documento, ct);
    }

    /// <summary>Quita un movimiento de una factura sin timbrar y regresa la factura con sus totales recalculados.</summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoEdicion> EliminarMovimientoAsync(ReferenciaDocumento referencia, int idMovimiento, CancellationToken ct)
    {
        var motivo = politica.ValidarEdicionDeDocumentos() ?? ValidarIdMovimiento(idMovimiento);
        if (motivo is not null)
        {
            return EdicionInvalida(motivo);
        }

        var (documento, rechazo) = await FacturaEditableAsync(referencia, AccionModificar, ct);
        if (documento is null)
        {
            return rechazo!;
        }

        var resultado = await gateway.EliminarMovimientoAsync(documento, idMovimiento, ct);
        return await ConTotalesAsync(resultado, documento, ct);
    }

    /// <summary>
    /// Cambia referencia, fecha, forma y método de pago u observaciones de una factura sin timbrar. Una factura timbrada ya no se
    /// edita.
    /// </summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoEdicion> ActualizarAsync(ReferenciaDocumento referencia, CambiosDocumento solicitud, CancellationToken ct)
    {
        var cambios = new CambiosDocumento(
            TextoLimpio(solicitud.Referencia)?.ToUpperInvariant(),
            solicitud.Fecha,
            TextoLimpio(solicitud.FormaPago),
            MetodosPago.Normalizar(solicitud.MetodoPago),
            TextoLimpio(solicitud.Observaciones));
        var motivo = politica.Validar(cambios);
        if (motivo is not null)
        {
            return EdicionInvalida(motivo);
        }

        var (documento, rechazo) = await FacturaEditableAsync(referencia, AccionModificar, ct);
        if (documento is null)
        {
            return rechazo!;
        }

        var resultado = await ConTotalesAsync(await gateway.ActualizarAsync(documento, cambios, ct), documento, ct);
        if (resultado.Tipo == TipoResultadoDocumento.Hecho && cambios.MetodoPago is { } metodoPago && resultado.Documento?.MetodoPago != metodoPago)
        {
            return resultado with
            {
                Tipo = TipoResultadoDocumento.ErrorSdk,
                Mensaje = $"Se pidió el método de pago {metodoPago} y CONTPAQi Comercial no lo guardó. Revise la factura en Comercial.",
            };
        }

        return resultado;
    }

    /// <summary>Borra una factura sin timbrar. Una timbrada no se borra: se cancela.</summary>
    /// <exception cref="SdkNoListoException">La sesión del SDK no está iniciada.</exception>
    public async Task<ResultadoEdicion> EliminarAsync(ReferenciaDocumento referencia, CancellationToken ct)
    {
        var motivo = politica.ValidarEdicionDeDocumentos();
        if (motivo is not null)
        {
            return EdicionInvalida(motivo);
        }

        var (documento, rechazo) = await FacturaEditableAsync(referencia, AccionEliminar, ct);
        if (documento is null)
        {
            return rechazo!;
        }

        return await gateway.EliminarAsync(documento, ct);
    }

    private const string AccionModificar = "modificar";
    private const string AccionEliminar = "eliminar";

    /// <summary>La factura, si existe y se puede modificar o eliminar: ni cancelada ni timbrada. Si no, el rechazo.</summary>
    private async Task<(Documento? Documento, ResultadoEdicion? Rechazo)> FacturaEditableAsync(ReferenciaDocumento referencia, string accion, CancellationToken ct)
    {
        referencia = Normalizar(referencia);
        var motivo = PoliticaEscritura.ValidarReferencia(referencia);
        if (motivo is not null)
        {
            return (null, EdicionInvalida(motivo));
        }

        ExigirSesion();
        var documento = await LocalizarAsync(referencia, ct);
        if (documento is null)
        {
            return (null, new ResultadoEdicion(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {referencia}."));
        }

        if (documento.Cancelado)
        {
            return (null, EdicionInvalida($"La factura está cancelada; no se puede {accion}.", documento));
        }

        if (string.IsNullOrWhiteSpace(documento.Uuid))
        {
            return (documento, null);
        }

        var mensaje = "La factura ya está timbrada; no se puede modificar.";
        if (accion == AccionEliminar)
        {
            mensaje = "La factura ya está timbrada; no se puede eliminar; cancélela.";
        }

        return (null, EdicionInvalida(mensaje, documento));
    }

    /// <summary>Vuelve a leer la factura después del cambio para regresar los totales que recalculó CONTPAQi Comercial.</summary>
    private async Task<ResultadoEdicion> ConTotalesAsync(ResultadoEdicion resultado, Documento documento, CancellationToken ct)
    {
        if (resultado.Tipo != TipoResultadoDocumento.Hecho)
        {
            return resultado;
        }

        var actualizado = await gateway.BuscarPorIdAsync(documento.Id, ct);
        if (actualizado is null)
        {
            return resultado with
            {
                Tipo = TipoResultadoDocumento.ErrorSdk,
                Mensaje = $"El cambio se aplicó, pero no se pudo volver a leer la factura {documento.Concepto} {documento.Serie} {documento.Folio}. Revísela en CONTPAQi Comercial antes de reintentar.",
            };
        }

        return resultado with { Documento = actualizado };
    }

    private static string? ValidarIdMovimiento(int idMovimiento)
    {
        if (idMovimiento > 0)
        {
            return null;
        }

        return "El movimientoId debe ser mayor que cero.";
    }

    private static ResultadoEdicion EdicionInvalida(string mensaje, Documento? documento = null) =>
        new(TipoResultadoDocumento.Invalido, documento, Mensaje: mensaje);

    public async Task<ResultadoCrearDocumento> CrearAbonoAsync(NuevoAbono solicitud, CancellationToken ct)
    {
        var abono = solicitud.Normalizado();
        var motivo = politica.Validar(abono);
        if (motivo is not null)
        {
            return AbonoInvalido(motivo);
        }

        ExigirSesion();
        var facturas = new List<FacturaAbonada>();
        foreach (var abonada in abono.Facturas)
        {
            var factura = await gateway.BuscarAsync(abonada.Concepto, abonada.Serie ?? string.Empty, abonada.Folio, ct);
            motivo = MotivoParaNoAbonar(abono, abonada, factura);
            if (motivo is not null)
            {
                return AbonoInvalido(motivo);
            }

            facturas.Add(abonada with { Uuid = factura!.Uuid });
        }

        return await gateway.CrearAbonoAsync(abono with { Facturas = facturas }, ct);
    }

    private static string? MotivoParaNoAbonar(NuevoAbono abono, FacturaAbonada abonada, Documento? factura)
    {
        if (factura is null)
        {
            return $"No existe la factura {abonada}.";
        }

        if (factura.Cancelado)
        {
            return $"La factura {abonada} está cancelada.";
        }

        if (string.IsNullOrWhiteSpace(factura.Uuid))
        {
            return $"La factura {abonada} no está timbrada; tímbrela antes de registrar el abono.";
        }

        if (!string.Equals(factura.ClienteCodigo, abono.ClienteCodigo, StringComparison.OrdinalIgnoreCase))
        {
            return $"La factura {abonada} es del cliente {factura.ClienteCodigo}, no de {abono.ClienteCodigo}.";
        }

        if (factura.IdMoneda != abono.IdMoneda)
        {
            return $"La factura {abonada} está en la moneda {factura.IdMoneda} y el abono en la moneda {abono.IdMoneda}; deben ser la misma.";
        }

        if (factura.Pendiente is { } pendiente && abonada.Importe > pendiente)
        {
            return $"El importe {abonada.Importe} es mayor que el saldo pendiente {pendiente} de la factura {abonada}.";
        }

        return null;
    }

    private static ResultadoCrearDocumento AbonoInvalido(string mensaje) =>
        new(TipoResultadoCrear.Invalido, Mensaje: mensaje);

    private void ExigirSesion()
    {
        var estado = sesion.Estado.Estado;
        if (estado != EstadoSesion.Lista)
        {
            throw new SdkNoListoException(estado);
        }
    }
}
