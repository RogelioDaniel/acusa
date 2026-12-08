namespace Acusa.Sdk.Application.Documentos;

public static class MetodosPago
{
    public const string UnaExhibicion = "PUE";
    public const string Parcialidades = "PPD";

    public static string? Normalizar(string? metodo)
    {
        if (string.IsNullOrWhiteSpace(metodo))
        {
            return null;
        }

        return metodo.Trim().ToUpperInvariant();
    }
}
