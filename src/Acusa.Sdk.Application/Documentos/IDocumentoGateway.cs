namespace Acusa.Sdk.Application.Documentos;

/// <summary>
/// Puerto hacia CONTPAQi para documentos. Busca, crea borradores, timbra y cancela; edita y borra solo facturas sin timbrar.
/// </summary>
public interface IDocumentoGateway
{
    /// <summary>Devuelve <c>null</c> si no existe.</summary>
    Task<Documento?> BuscarAsync(string concepto, string serie, long folio, CancellationToken ct);

    /// <summary>Devuelve <c>null</c> si no existe.</summary>
    Task<Documento?> BuscarPorIdAsync(int id, CancellationToken ct);

    /// <summary>Crea el documento ya validado. Consume un folio del concepto.</summary>
    Task<ResultadoCrearDocumento> CrearAsync(NuevoDocumento documento, CancellationToken ct);

    Task<ResultadoCrearDocumento> CrearAbonoAsync(NuevoAbono abono, CancellationToken ct);

    /// <summary>
    /// Timbra un documento que ya existe y no está timbrado. Lo valida el servicio; aquí solo se ejecuta.
    /// Timbrar consume un timbre del PAC y no se deshace: solo se puede cancelar.
    /// </summary>
    Task<ResultadoDocumento> EmitirAsync(Documento documento, string claveCertificado, CancellationToken ct);

    /// <summary>
    /// Pide a CONTPAQi que deje el XML y/o el PDF del CFDI en disco y devuelve lo que encuentre. El servicio ya comprobó
    /// que el documento está timbrado.
    /// </summary>
    Task<ResultadoArchivos> EntregarArchivosAsync(Documento documento, FormatoArchivo formato, bool incluirContenido, CancellationToken ct);

    /// <summary>
    /// Cancela un documento. Si está timbrado usa el motivo del SAT (y el UUID que lo sustituye con el motivo 01);
    /// si es un borrador sin timbrar, lo cancela en CONTPAQi sin tocar al SAT.
    /// </summary>
    Task<ResultadoDocumento> CancelarAsync(Documento documento, string? motivo, string? uuidSustituto, string? claveCertificado, CancellationToken ct);

    /// <summary>Movimientos del documento, en su orden.</summary>
    Task<IReadOnlyList<Movimiento>> ListarMovimientosAsync(Documento documento, CancellationToken ct);

    /// <summary>
    /// Agrega un movimiento a una factura guardada. El servicio ya comprobó que la factura existe y no está timbrada ni
    /// cancelada; el gateway revisa el producto, el concepto y los decimales de la empresa como al crear.
    /// </summary>
    Task<ResultadoEdicion> AgregarMovimientoAsync(Documento documento, NuevaPartida movimiento, CancellationToken ct);

    /// <summary>Cambia un movimiento de la factura. Responde <see cref="TipoResultadoDocumento.NoEncontrado"/> si el movimiento no es de ella.</summary>
    Task<ResultadoEdicion> ActualizarMovimientoAsync(Documento documento, int idMovimiento, CambiosMovimiento cambios, CancellationToken ct);

    /// <summary>Borra un movimiento de la factura. Responde <see cref="TipoResultadoDocumento.NoEncontrado"/> si el movimiento no es de ella.</summary>
    Task<ResultadoEdicion> EliminarMovimientoAsync(Documento documento, int idMovimiento, CancellationToken ct);

    /// <summary>Cambia referencia, fecha, forma y método de pago u observaciones de la factura.</summary>
    Task<ResultadoEdicion> ActualizarAsync(Documento documento, CambiosDocumento cambios, CancellationToken ct);

    /// <summary>Borra la factura. El servicio ya comprobó que no está timbrada.</summary>
    Task<ResultadoEdicion> EliminarAsync(Documento documento, CancellationToken ct);
}
