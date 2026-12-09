namespace Acusa.Sdk.Integration.Contpaqi;

internal static class ImporteConImpuesto
{
    public const decimal Centavo = 0.01m;
    private const int Decimales = 2;

    public static decimal NetoParaTotal(decimal total, decimal porcentajeImpuesto)
    {
        if (porcentajeImpuesto <= 0m)
        {
            return total;
        }

        var aproximado = Redondear(total / (1m + porcentajeImpuesto / 100m));
        decimal[] candidatos = [aproximado - Centavo, aproximado, aproximado + Centavo];
        foreach (var candidato in candidatos)
        {
            if (TotalConImpuesto(candidato, porcentajeImpuesto) == total)
            {
                return candidato;
            }
        }

        foreach (var candidato in candidatos)
        {
            if (TotalConImpuesto(candidato, porcentajeImpuesto) > total)
            {
                return candidato;
            }
        }

        return aproximado + Centavo;
    }

    public static decimal TotalConImpuesto(decimal neto, decimal porcentajeImpuesto) =>
        neto + Redondear(neto * porcentajeImpuesto / 100m);

    private static decimal Redondear(decimal importe) =>
        Math.Round(importe, Decimales, MidpointRounding.AwayFromZero);
}
