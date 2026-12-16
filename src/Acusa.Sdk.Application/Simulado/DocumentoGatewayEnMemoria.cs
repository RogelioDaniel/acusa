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

    public Task<ResultadoDocumento> CancelarAsync(Documento documento, string? motivo, string? uuidSustituto, CancellationToken ct)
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
        var neto = documento.Partidas.Sum(p => p.Unidades * p.Precio);
        var impuestos = documento.Partidas.Sum(p =>
        {
            var importe = p.Unidades * p.Precio;
            return importe * ((p.IvaPorcentaje ?? 0m) + (p.IepsPorcentaje ?? 0m) - (p.RetencionIvaPorcentaje ?? 0m)) / 100m;
        });
        var hayImpuestos = documento.Partidas.Any(p => p.IvaPorcentaje is not null || p.IepsPorcentaje is not null || p.RetencionIvaPorcentaje is not null);
        var fecha = (documento.Fecha?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Now).ToString("MM/dd/yyyy", CultureInfo.InvariantCulture) + " 00:00:00:000";

        var creado = new Documento(
            Id: Interlocked.Increment(ref _ultimoId),
            documento.Concepto,
            string.IsNullOrEmpty(serie) ? null : serie,
            folio,
            fecha,
            documento.ClienteCodigo,
            documento.Referencia,
            neto,
            Total: Math.Round(hayImpuestos ? neto + impuestos : neto * (1 + TasaIva), 2),
            Cancelado: false,
            Uuid: null,
            documento.IdMoneda,
            documento.TipoCambio,
            documento.MetodoPago);
        creado = creado with { Pendiente = creado.Total };

        _documentos[(documento.Concepto, serie, folio)] = creado;
        Relacionar(creado.Id, documento.Relacion);
        return new ResultadoCrearDocumento(TipoResultadoCrear.Creado, creado);
    }
}
