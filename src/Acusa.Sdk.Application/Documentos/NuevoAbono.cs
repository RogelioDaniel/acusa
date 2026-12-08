using Acusa.Sdk.Application.Clientes;

namespace Acusa.Sdk.Application.Documentos;

public sealed record FacturaAbonada(string Concepto, string? Serie, long Folio, decimal Importe, string? Uuid = null)
{
    public override string ToString()
    {
        if (string.IsNullOrEmpty(Serie))
        {
            return $"{Concepto} {Folio}";
        }

        return $"{Concepto} {Serie} {Folio}";
    }
}

public sealed record NuevoAbono(
    string Concepto,
    string? Serie,
    string ClienteCodigo,
    string Referencia,
    decimal Importe,
    IReadOnlyList<FacturaAbonada> Facturas,
    DateOnly? Fecha = null,
    string? FormaPago = null,
    int IdMoneda = 1,
    decimal TipoCambio = 1m,
    string? TipoRelacion = null)
{
    public NuevoAbono Normalizado()
    {
        string? formaPago = null;
        if (!string.IsNullOrWhiteSpace(FormaPago))
        {
            formaPago = FormaPago.Trim();
        }

        string? tipoRelacion = null;
        if (!string.IsNullOrWhiteSpace(TipoRelacion))
        {
            tipoRelacion = TipoRelacion.Trim();
        }

        return this with
        {
            Concepto = Mayusculas(Concepto),
            Serie = Mayusculas(Serie),
            ClienteCodigo = PoliticaEscritura.NormalizarCodigo(ClienteCodigo),
            Referencia = Mayusculas(Referencia),
            Facturas = (Facturas ?? [])
                .Select(factura => factura with { Concepto = Mayusculas(factura.Concepto), Serie = Mayusculas(factura.Serie) })
                .ToList(),
            FormaPago = formaPago,
            TipoRelacion = tipoRelacion,
        };
    }

    public RelacionCfdi? RelacionConFacturas()
    {
        if (TipoRelacion is null)
        {
            return null;
        }

        return new RelacionCfdi(TipoRelacion, Facturas.Select(factura => factura.Uuid ?? string.Empty).ToList());
    }

    private static string Mayusculas(string? texto) => (texto ?? string.Empty).Trim().ToUpperInvariant();
}
