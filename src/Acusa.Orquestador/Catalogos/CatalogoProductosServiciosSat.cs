using System.Globalization;

namespace Acusa.Orquestador.Catalogos;

/// <summary>
/// Claves de producto o servicio del SAT (c_ClaveProdServ del catálogo catCFDI de CFDI 4.0). El archivo va incrustado en
/// Central y se carga una sola vez; para actualizarlo se reemplaza productos-servicios-cfdi.tsv con el catálogo nuevo.
/// </summary>
public static class CatalogoProductosServiciosSat
{
    private const string Recurso = "productos-servicios-cfdi.tsv";

    private static readonly Lazy<IReadOnlyDictionary<string, Vigencia>> s_claves = new(Cargar);

    public static int Total => s_claves.Value.Count;

    public static bool EstaVigente(string clave, DateOnly fecha)
    {
        if (!s_claves.Value.TryGetValue(clave, out var vigencia))
        {
            return false;
        }

        return vigencia.Inicio <= fecha && (vigencia.Fin is null || fecha <= vigencia.Fin);
    }

    private static Dictionary<string, Vigencia> Cargar()
    {
        using var flujo = typeof(CatalogoProductosServiciosSat).Assembly.GetManifestResourceStream(Recurso)
            ?? throw new InvalidOperationException($"Falta el recurso {Recurso} en Acusa Central");
        using var lector = new StreamReader(flujo);
        var claves = new Dictionary<string, Vigencia>(StringComparer.Ordinal);
        lector.ReadLine();
        while (lector.ReadLine() is { } linea)
        {
            var columnas = linea.TrimEnd('\r').Split('\t');
            if (columnas.Length < 4 || columnas[0].Length == 0)
            {
                continue;
            }

            claves[columnas[0]] = new Vigencia(Fecha(columnas[2]) ?? DateOnly.MinValue, Fecha(columnas[3]));
        }

        return claves;
    }

    private static DateOnly? Fecha(string texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
        {
            return null;
        }

        return DateOnly.ParseExact(texto.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private readonly record struct Vigencia(DateOnly Inicio, DateOnly? Fin);
}
