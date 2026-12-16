using Acusa.Sdk.Application.Documentos;

namespace Acusa.Sdk.Integration.Contpaqi;

internal sealed record ImpuestoPorAsignar(string Campo, decimal Porcentaje);

/// <summary>Impuestos de una partida y los campos de CONTPAQi Comercial donde se asignan.</summary>
internal static class ImpuestosDelMovimiento
{
    /// <summary>Valor de CUSAIMPUESTO1, CUSAIMPUESTO2 y CUSARETENCION2 en un concepto que tiene ese impuesto «Sin uso».</summary>
    public const string SinUso = "1";

    private sealed record Impuesto(string Nombre, string CampoPorcentaje, string CampoUso, Func<NuevaPartida, decimal?> PorcentajeDe);

    private static readonly Impuesto[] s_impuestos =
    [
        new("IVA", "CPORCENTAJEIMPUESTO1", "CUSAIMPUESTO1", partida => partida.IvaPorcentaje),
        new("IEPS", "CPORCENTAJEIMPUESTO2", "CUSAIMPUESTO2", partida => partida.IepsPorcentaje),
        new("retención de IVA", "CPORCENTAJERETENCION2", "CUSARETENCION2", partida => partida.RetencionIvaPorcentaje),
    ];

    /// <summary>
    /// Los porcentajes que trae la orden, incluido el cero: si no se asigna, Comercial aplica el que tenga configurado (16 % de IVA).
    /// </summary>
    public static IReadOnlyList<ImpuestoPorAsignar> PorAsignar(NuevaPartida partida)
    {
        var porAsignar = new List<ImpuestoPorAsignar>();
        foreach (var impuesto in s_impuestos)
        {
            if (impuesto.PorcentajeDe(partida) is { } porcentaje)
            {
                porAsignar.Add(new ImpuestoPorAsignar(impuesto.CampoPorcentaje, porcentaje));
            }
        }

        return porAsignar;
    }

    /// <summary>Comercial ignora sin avisar un impuesto que el concepto no usa; aquí se detecta antes de consumir un folio.</summary>
    public static string? SinUsoEnElConcepto(IReadOnlyList<NuevaPartida> partidas, string concepto, Func<string, string> datoDelConcepto)
    {
        foreach (var impuesto in s_impuestos)
        {
            var sePide = partidas.Any(partida => impuesto.PorcentajeDe(partida) > 0m);
            if (sePide && datoDelConcepto(impuesto.CampoUso) == SinUso)
            {
                return $"El concepto {concepto} tiene {impuesto.Nombre} «Sin uso» en CONTPAQi Comercial y no lo aplicaría. Actívelo en la pestaña «Impuestos y descuentos» del concepto o quite ese porcentaje del movimiento.";
            }
        }

        return null;
    }
}
