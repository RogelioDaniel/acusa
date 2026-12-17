using System.Collections.Concurrent;
using System.Globalization;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;

namespace Acusa.Sdk.Application.Simulado;

/// <summary>
/// Documentos en memoria. Como en CONTPAQi, el cliente y los productos deben existir y cada documento
/// consume el siguiente folio del concepto y la serie. El IVA del 16 % es una suposición de la simulación:
/// el SDK real calcula los impuestos con la configuración de cada producto.
/// </summary>
public sealed class DocumentoGatewayEnMemoria(IClienteGateway clientes, IProductoGateway productos) : IDocumentoGateway
{
    private const decimal TasaIva = 0.16m;
    private const int TipoDireccionEnvio = 1;

    private readonly ConcurrentDictionary<(string Concepto, string Serie, long Folio), Documento> _documentos = new();
    private readonly ConcurrentDictionary<(string Concepto, string Serie), long> _folios = new();
    private readonly ConcurrentDictionary<int, RelacionCfdi> _relaciones = new();
    private readonly ConcurrentDictionary<int, IReadOnlyList<FacturaAbonada>> _abonos = new();
    private int _ultimoId;

    public Task<Documento?> BuscarAsync(string concepto, string serie, long folio, CancellationToken ct) =>
        Task.FromResult(_documentos.TryGetValue((concepto, serie, folio), out var d) ? d : null);

    public Task<Documento?> BuscarPorIdAsync(int id, CancellationToken ct) =>
        Task.FromResult(_documentos.Values.FirstOrDefault(d => d.Id == id));

    /// <summary>Simula el PAC: asigna un UUID nuevo. No hay certificado ni SAT en la simulación.</summary>
    public Task<ResultadoDocumento> EmitirAsync(Documento documento, string claveCertificado, CancellationToken ct)
    {
        var timbrado = documento with { Uuid = Guid.NewGuid().ToString().ToUpperInvariant() };
        Guardar(timbrado);
        return Task.FromResult(new ResultadoDocumento(TipoResultadoDocumento.Hecho, timbrado));
    }

    /// <summary>Simula la entrega: un XML mínimo y un PDF ficticio, sin tocar el disco.</summary>
    public Task<ResultadoArchivos> EntregarArchivosAsync(Documento documento, FormatoArchivo formato, bool incluirContenido, CancellationToken ct)
    {
        var archivos = new List<ArchivoEntregado>();
        if (formato is FormatoArchivo.Xml or FormatoArchivo.Ambos)
        {
            var xml = System.Text.Encoding.UTF8.GetBytes($"<cfdi:Comprobante Folio=\"{documento.Folio}\" Serie=\"{documento.Serie}\"><TimbreFiscalDigital UUID=\"{documento.Uuid}\"/></cfdi:Comprobante>");
            archivos.Add(new ArchivoEntregado("xml", $"simulado\\{documento.Uuid}.xml", xml.Length, incluirContenido ? Convert.ToBase64String(xml) : null));
        }

        if (formato is FormatoArchivo.Pdf or FormatoArchivo.Ambos)
        {
            var pdf = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 simulado");
            archivos.Add(new ArchivoEntregado("pdf", $"simulado\\{documento.Uuid}.pdf", pdf.Length, incluirContenido ? Convert.ToBase64String(pdf) : null));
        }

        return Task.FromResult(new ResultadoArchivos(TipoResultadoDocumento.Hecho, documento, archivos));
    }

    public Task<ResultadoDocumento> CancelarAsync(Documento documento, string? motivo, string? uuidSustituto, string? claveCertificado, CancellationToken ct)
    {
        var cancelado = documento with { Cancelado = true };
        Guardar(cancelado);
        if (_abonos.TryRemove(documento.Id, out var facturas))
        {
            AjustarSaldos(facturas, 1);
        }

        return Task.FromResult(new ResultadoDocumento(TipoResultadoDocumento.Hecho, cancelado));
    }

    public IReadOnlyDictionary<int, RelacionCfdi> Relaciones => _relaciones;

    public async Task<ResultadoCrearDocumento> CrearAbonoAsync(NuevoAbono abono, CancellationToken ct)
    {
        if (await clientes.BuscarAsync(abono.ClienteCodigo, ct) is null)
        {
            return new ResultadoCrearDocumento(TipoResultadoCrear.Invalido, Mensaje: $"No existe el cliente {abono.ClienteCodigo}.");
        }

        var serie = abono.Serie ?? string.Empty;
        var folio = _folios.AddOrUpdate((abono.Concepto, serie), 1, (_, actual) => actual + 1);
        var fecha = (abono.Fecha?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Now).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) + " 00:00:00:000";
        string? serieDelDocumento = null;
        if (serie.Length > 0)
        {
            serieDelDocumento = serie;
        }

        var creado = new Documento(
            Interlocked.Increment(ref _ultimoId),
            abono.Concepto,
            serieDelDocumento,
            folio,
            fecha,
            abono.ClienteCodigo,
            abono.Referencia,
            abono.Importe,
            abono.Importe,
            Cancelado: false,
            Uuid: null,
            abono.IdMoneda,
            abono.TipoCambio,
            Pendiente: abono.Importe - abono.Facturas.Sum(factura => factura.Importe));
        Guardar(creado);
        Relacionar(creado.Id, abono.RelacionConFacturas());
        _abonos[creado.Id] = abono.Facturas;
        AjustarSaldos(abono.Facturas, -1);
        return new ResultadoCrearDocumento(TipoResultadoCrear.Creado, creado);
    }

    private void Relacionar(int idDocumento, RelacionCfdi? relacion)
    {
        if (relacion is not null)
        {
            _relaciones[idDocumento] = relacion;
        }
    }

    private void AjustarSaldos(IReadOnlyList<FacturaAbonada> facturas, int signo)
    {
        foreach (var abonada in facturas)
        {
            if (_documentos.TryGetValue((abonada.Concepto, abonada.Serie ?? string.Empty, abonada.Folio), out var factura))
            {
                Guardar(factura with { Pendiente = factura.Pendiente + signo * abonada.Importe });
            }
        }
    }

    private void Guardar(Documento d) => _documentos[(d.Concepto, d.Serie ?? string.Empty, d.Folio)] = d;

    /// <summary>El último documento que se pidió crear, tal como llegó; sirve para revisar lo que se enviaría a CONTPAQi Comercial.</summary>
    public NuevoDocumento? UltimoCreado { get; private set; }

    public async Task<ResultadoCrearDocumento> CrearAsync(NuevoDocumento documento, CancellationToken ct)
    {
        UltimoCreado = documento;
        if (await clientes.BuscarAsync(documento.ClienteCodigo, ct) is null)
        {
            return new ResultadoCrearDocumento(TipoResultadoCrear.Invalido, Mensaje: $"No existe el cliente {documento.ClienteCodigo}.");
        }

        foreach (var partida in documento.Partidas)
        {
            if (await productos.BuscarAsync(partida.ProductoCodigo, ct) is null)
            {
                return new ResultadoCrearDocumento(TipoResultadoCrear.Invalido, Mensaje: $"No existe el producto {partida.ProductoCodigo}.");
            }
        }

        if (documento.IdDireccionEnvio is { } idDireccionEnvio)
        {
            var direcciones = await clientes.ListarDireccionesAsync(documento.ClienteCodigo, ct) ?? [];
            if (!direcciones.Any(direccion => direccion.IdDireccion == idDireccionEnvio && direccion.Tipo == TipoDireccionEnvio))
            {
                return new ResultadoCrearDocumento(
                    TipoResultadoCrear.Invalido,
                    Mensaje: $"La dirección de envío {idDireccionEnvio} no es del cliente {documento.ClienteCodigo}.");
            }
        }

        var serie = documento.Serie ?? string.Empty;
        var folio = _folios.AddOrUpdate((documento.Concepto, serie), 1, (_, actual) => actual + 1);
        var fecha = (documento.Fecha?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Now).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) + " 00:00:00:000";
        var movimientos = documento.Partidas.Select(partida => new MovimientoGuardado(Interlocked.Increment(ref _ultimoMovimiento), partida)).ToList();

        var creado = new Documento(
            Id: Interlocked.Increment(ref _ultimoId),
            documento.Concepto,
            string.IsNullOrEmpty(serie) ? null : serie,
            folio,
            fecha,
            documento.ClienteCodigo,
            documento.Referencia,
            Neto: 0m,
            Total: 0m,
            Cancelado: false,
            Uuid: null,
            documento.IdMoneda,
            documento.TipoCambio,
            documento.MetodoPago,
            FormaPago: documento.FormaPago);
        creado = ConTotales(creado, movimientos);

        _movimientos[creado.Id] = movimientos;
        _documentos[(documento.Concepto, serie, folio)] = creado;
        Relacionar(creado.Id, documento.Relacion);
        return new ResultadoCrearDocumento(TipoResultadoCrear.Creado, creado);
    }

    private sealed record MovimientoGuardado(int Id, NuevaPartida Partida);

    private readonly ConcurrentDictionary<int, List<MovimientoGuardado>> _movimientos = new();
    private readonly object _candadoMovimientos = new();
    private int _ultimoMovimiento;

    public Task<IReadOnlyList<Movimiento>> ListarMovimientosAsync(Documento documento, CancellationToken ct)
    {
        lock (_candadoMovimientos)
        {
            return Task.FromResult<IReadOnlyList<Movimiento>>(MovimientosLeidos(documento.Id));
        }
    }

    /// <summary>Como en CONTPAQi, el producto debe existir. El concepto y los decimales de la empresa no se simulan.</summary>
    public async Task<ResultadoEdicion> AgregarMovimientoAsync(Documento documento, NuevaPartida movimiento, CancellationToken ct)
    {
        if (await productos.BuscarAsync(movimiento.ProductoCodigo, ct) is null)
        {
            return new ResultadoEdicion(TipoResultadoDocumento.Invalido, Mensaje: $"No existe el producto {movimiento.ProductoCodigo}.");
        }

        lock (_candadoMovimientos)
        {
            if (!_documentos.ContainsKey(Clave(documento)))
            {
                return Inexistente(documento);
            }

            var agregado = new MovimientoGuardado(Interlocked.Increment(ref _ultimoMovimiento), movimiento);
            var movimientos = _movimientos.GetOrAdd(documento.Id, _ => []);
            movimientos.Add(agregado);
            return Modificado(documento, agregado.Id);
        }
    }

    public Task<ResultadoEdicion> ActualizarMovimientoAsync(Documento documento, int idMovimiento, CambiosMovimiento cambios, CancellationToken ct)
    {
        lock (_candadoMovimientos)
        {
            var movimientos = _movimientos.GetOrAdd(documento.Id, _ => []);
            var indice = movimientos.FindIndex(movimiento => movimiento.Id == idMovimiento);
            if (indice < 0)
            {
                return Task.FromResult(MovimientoAjeno(documento, idMovimiento));
            }

            var partida = movimientos[indice].Partida;
            movimientos[indice] = movimientos[indice] with
            {
                Partida = partida with
                {
                    Unidades = cambios.Unidades ?? partida.Unidades,
                    Precio = cambios.Precio ?? partida.Precio,
                    IvaPorcentaje = cambios.IvaPorcentaje ?? partida.IvaPorcentaje,
                    RetencionIvaPorcentaje = cambios.RetencionIvaPorcentaje ?? partida.RetencionIvaPorcentaje,
                    IepsPorcentaje = cambios.IepsPorcentaje ?? partida.IepsPorcentaje,
                    Observaciones = cambios.Observaciones ?? partida.Observaciones,
                },
            };
            return Task.FromResult(Modificado(documento, idMovimiento));
        }
    }

    public Task<ResultadoEdicion> EliminarMovimientoAsync(Documento documento, int idMovimiento, CancellationToken ct)
    {
        lock (_candadoMovimientos)
        {
            var movimientos = _movimientos.GetOrAdd(documento.Id, _ => []);
            if (movimientos.RemoveAll(movimiento => movimiento.Id == idMovimiento) == 0)
            {
                return Task.FromResult(MovimientoAjeno(documento, idMovimiento));
            }

            return Task.FromResult(Modificado(documento, null));
        }
    }

    public Task<ResultadoEdicion> ActualizarAsync(Documento documento, CambiosDocumento cambios, CancellationToken ct)
    {
        lock (_candadoMovimientos)
        {
            if (!_documentos.TryGetValue(Clave(documento), out var actual))
            {
                return Task.FromResult(Inexistente(documento));
            }

            var fecha = actual.Fecha;
            if (cambios.Fecha is { } fechaNueva)
            {
                fecha = fechaNueva.ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) + " 00:00:00:000";
            }

            var actualizado = actual with
            {
                Referencia = cambios.Referencia ?? actual.Referencia,
                Fecha = fecha,
                FormaPago = cambios.FormaPago ?? actual.FormaPago,
                MetodoPago = cambios.MetodoPago ?? actual.MetodoPago,
                Observaciones = cambios.Observaciones ?? actual.Observaciones,
            };
            Guardar(actualizado);
            return Task.FromResult(new ResultadoEdicion(TipoResultadoDocumento.Hecho, actualizado));
        }
    }

    public Task<ResultadoEdicion> EliminarAsync(Documento documento, CancellationToken ct)
    {
        lock (_candadoMovimientos)
        {
            if (!_documentos.TryRemove(Clave(documento), out var eliminado))
            {
                return Task.FromResult(Inexistente(documento));
            }

            _movimientos.TryRemove(eliminado.Id, out _);
            _relaciones.TryRemove(eliminado.Id, out _);
            return Task.FromResult(new ResultadoEdicion(TipoResultadoDocumento.Hecho, eliminado));
        }
    }

    /// <summary>Recalcula los totales de la factura con sus movimientos actuales y la guarda, como hace CONTPAQi al cambiarlos.</summary>
    private ResultadoEdicion Modificado(Documento documento, int? idMovimiento)
    {
        if (!_documentos.TryGetValue(Clave(documento), out var actual))
        {
            return Inexistente(documento);
        }

        var recalculado = ConTotales(actual, _movimientos.GetOrAdd(actual.Id, _ => []));
        Guardar(recalculado);
        var movimiento = MovimientosLeidos(actual.Id).FirstOrDefault(leido => leido.Id == idMovimiento);
        return new ResultadoEdicion(TipoResultadoDocumento.Hecho, recalculado, movimiento);
    }

    private List<Movimiento> MovimientosLeidos(int idDocumento)
    {
        var movimientos = _movimientos.GetOrAdd(idDocumento, _ => []);
        var hayImpuestos = HayImpuestos(movimientos);
        return movimientos.Select((guardado, indice) => Leido(guardado, indice + 1, hayImpuestos)).ToList();
    }

    /// <summary>
    /// Sin porcentajes en ninguna partida se supone IVA del 16 %; con alguno, la partida que no trae IVA va sin él. Es la misma regla
    /// con la que se calculaba el total al crear.
    /// </summary>
    private static Documento ConTotales(Documento documento, IReadOnlyList<MovimientoGuardado> movimientos)
    {
        var hayImpuestos = HayImpuestos(movimientos);
        var neto = movimientos.Sum(movimiento => Importe(movimiento.Partida));
        var impuestos = movimientos.Sum(movimiento => Importe(movimiento.Partida) * TasaNeta(movimiento.Partida, hayImpuestos) / 100m);
        var total = Math.Round(neto + impuestos, 2);
        return documento with { Neto = neto, Total = total, Pendiente = total };
    }

    private static Movimiento Leido(MovimientoGuardado guardado, int numero, bool hayImpuestos)
    {
        var partida = guardado.Partida;
        var neto = Math.Round(Importe(partida), 2);
        var ivaPorcentaje = IvaDe(partida, hayImpuestos);
        var iepsPorcentaje = partida.IepsPorcentaje ?? 0m;
        var retencionPorcentaje = partida.RetencionIvaPorcentaje ?? 0m;
        var iva = Math.Round(neto * ivaPorcentaje / 100m, 2);
        var ieps = Math.Round(neto * iepsPorcentaje / 100m, 2);
        var retencion = Math.Round(neto * retencionPorcentaje / 100m, 2);
        return new Movimiento(
            guardado.Id,
            numero,
            partida.ProductoCodigo,
            partida.Unidades,
            partida.Precio,
            neto,
            Descuento: 0m,
            ivaPorcentaje,
            iva,
            iepsPorcentaje,
            ieps,
            retencionPorcentaje,
            retencion,
            neto + iva + ieps - retencion,
            partida.Observaciones);
    }

    private static bool HayImpuestos(IReadOnlyList<MovimientoGuardado> movimientos) =>
        movimientos.Any(movimiento =>
            movimiento.Partida.IvaPorcentaje is not null || movimiento.Partida.IepsPorcentaje is not null || movimiento.Partida.RetencionIvaPorcentaje is not null);

    private static decimal IvaDe(NuevaPartida partida, bool hayImpuestos)
    {
        if (partida.IvaPorcentaje is { } porcentaje)
        {
            return porcentaje;
        }

        if (hayImpuestos)
        {
            return 0m;
        }

        return TasaIva * 100m;
    }

    private static decimal TasaNeta(NuevaPartida partida, bool hayImpuestos) =>
        IvaDe(partida, hayImpuestos) + (partida.IepsPorcentaje ?? 0m) - (partida.RetencionIvaPorcentaje ?? 0m);

    private static decimal Importe(NuevaPartida partida) => partida.Unidades * partida.Precio;

    private static (string Concepto, string Serie, long Folio) Clave(Documento documento) =>
        (documento.Concepto, documento.Serie ?? string.Empty, documento.Folio);

    private static ResultadoEdicion Inexistente(Documento documento) =>
        new(TipoResultadoDocumento.NoEncontrado, Mensaje: $"No existe el documento {Descripcion(documento)}.");

    private static ResultadoEdicion MovimientoAjeno(Documento documento, int idMovimiento) =>
        new(TipoResultadoDocumento.NoEncontrado, Mensaje: $"La factura {Descripcion(documento)} no tiene el movimiento {idMovimiento}.");

    private static string Descripcion(Documento documento) =>
        $"{documento.Concepto} {documento.Serie} {documento.Folio}".Replace("  ", " ");
}
