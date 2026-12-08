namespace Acusa.Sdk.Application.Documentos;

public sealed record RelacionCfdi(string Tipo, IReadOnlyList<string> Uuids)
{
    public RelacionCfdi Normalizada() =>
        new(
            (Tipo ?? string.Empty).Trim(),
            (Uuids ?? []).Select(uuid => (uuid ?? string.Empty).Trim().ToUpperInvariant()).Distinct().ToList());
}

public static class TiposRelacion
{
    public const string NotaCredito = "01";
    public const string Devolucion = "03";
    public const string Sustitucion = "04";

    public static bool Valido(string? tipo) => tipo is "01" or "02" or "03" or "04" or "05" or "06" or "07";
}
