namespace Acusa.Sdk.Application.Documentos;

/// <summary>Movimiento de un documento leído de CONTPAQi (tabla admMovimientos).</summary>
/// <param name="Id">CIDMOVIMIENTO: identifica el movimiento al actualizarlo o eliminarlo.</param>
/// <param name="Numero">CNUMEROMOVIMIENTO: orden del movimiento dentro del documento.</param>
/// <param name="ProductoCodigo">Código del producto (de CIDPRODUCTO).</param>
/// <param name="Unidades">CUNIDADES.</param>
/// <param name="Precio">CPRECIO.</param>
/// <param name="Neto">CNETO: unidades por precio.</param>
/// <param name="Descuento">CDESCUENTO1.</param>
/// <param name="IvaPorcentaje">CPORCENTAJEIMPUESTO1.</param>
/// <param name="Iva">CIMPUESTO1.</param>
/// <param name="IepsPorcentaje">CPORCENTAJEIMPUESTO2.</param>
/// <param name="Ieps">CIMPUESTO2.</param>
/// <param name="RetencionIvaPorcentaje">CPORCENTAJERETENCION2.</param>
/// <param name="RetencionIva">CRETENCION2.</param>
/// <param name="Total">CTOTAL.</param>
/// <param name="Observaciones">COBSERVAMOV, sin el espacio con que se separan del nombre del producto en el XML.</param>
public sealed record Movimiento(
    int Id,
    int Numero,
    string ProductoCodigo,
    decimal Unidades,
    decimal Precio,
    decimal Neto,
    decimal Descuento,
    decimal IvaPorcentaje,
    decimal Iva,
    decimal IepsPorcentaje,
    decimal Ieps,
    decimal RetencionIvaPorcentaje,
    decimal RetencionIva,
    decimal Total,
    string? Observaciones);

/// <summary>Cambios a un movimiento de una factura sin timbrar. Un campo vacío no se toca; el producto no se cambia.</summary>
/// <param name="Unidades">Mayor que cero.</param>
/// <param name="Precio">Precio unitario; no puede ser negativo.</param>
/// <param name="IvaPorcentaje">Porcentaje de IVA (CPORCENTAJEIMPUESTO1), de 0 a 100.</param>
/// <param name="RetencionIvaPorcentaje">Porcentaje de retención de IVA (CPORCENTAJERETENCION2), de 0 a 100.</param>
/// <param name="IepsPorcentaje">Porcentaje de IEPS (CPORCENTAJEIMPUESTO2), de 0 a 100.</param>
/// <param name="Observaciones">Observaciones del movimiento (COBSERVAMOV).</param>
public sealed record CambiosMovimiento(
    decimal? Unidades = null,
    decimal? Precio = null,
    decimal? IvaPorcentaje = null,
    decimal? RetencionIvaPorcentaje = null,
    decimal? IepsPorcentaje = null,
    string? Observaciones = null)
{
    public bool EstaVacio =>
        Unidades is null && Precio is null && IvaPorcentaje is null && RetencionIvaPorcentaje is null && IepsPorcentaje is null
        && string.IsNullOrWhiteSpace(Observaciones);
}

/// <summary>Cambios a los datos generales de una factura sin timbrar. Un campo vacío no se toca.</summary>
/// <param name="Referencia">CREFERENCIA, hasta 20 caracteres.</param>
/// <param name="Fecha">CFECHA.</param>
/// <param name="FormaPago">Clave SAT de la forma de pago, por ejemplo 03 o 99.</param>
/// <param name="MetodoPago">PUE o PPD: CONTPAQi Comercial lo guarda como el número de parcialidades.</param>
/// <param name="Observaciones">COBSERVACIONES del documento.</param>
public sealed record CambiosDocumento(
    string? Referencia = null,
    DateOnly? Fecha = null,
    string? FormaPago = null,
    string? MetodoPago = null,
    string? Observaciones = null)
{
    public bool EstaVacio =>
        string.IsNullOrWhiteSpace(Referencia) && Fecha is null && string.IsNullOrWhiteSpace(FormaPago)
        && string.IsNullOrWhiteSpace(MetodoPago) && string.IsNullOrWhiteSpace(Observaciones);
}

/// <summary>Resultado de modificar o eliminar una factura sin timbrar, o uno de sus movimientos.</summary>
/// <param name="Documento">La factura con sus totales después del cambio; al eliminarla, como estaba antes de borrarse.</param>
/// <param name="Movimiento">El movimiento agregado o actualizado, tal como quedó.</param>
public sealed record ResultadoEdicion(
    TipoResultadoDocumento Tipo,
    Documento? Documento = null,
    Movimiento? Movimiento = null,
    string? Mensaje = null,
    int? CodigoSdk = null);

/// <summary>Resultado de consultar los movimientos de una factura.</summary>
public sealed record ResultadoMovimientos(
    TipoResultadoDocumento Tipo,
    Documento? Documento = null,
    IReadOnlyList<Movimiento>? Movimientos = null,
    string? Mensaje = null,
    int? CodigoSdk = null);
