using System.Globalization;
using Acusa.Sdk.Application.Documentos;

namespace Acusa.Sdk.Integration.Contpaqi;

internal sealed record DatoDelMovimiento(string Campo, string Valor);

/// <summary>Datos que se asignan al movimiento después de darlo de alta: los impuestos que trae la orden y las observaciones.</summary>
internal static class DatosDelMovimiento
{
    /// <summary>Observaciones del movimiento en admMovimientos.</summary>
    public const string CampoObservaciones = "COBSERVAMOV";

    /// <summary>Comercial pega las observaciones al nombre del producto en la descripción del XML sin separarlas; este espacio las separa.</summary>
    public const string SeparadorDelNombre = " ";

    public static IReadOnlyList<DatoDelMovimiento> PorAsignar(NuevaPartida partida)
    {
        var datos = ImpuestosDelMovimiento.PorAsignar(partida)
            .Select(impuesto => new DatoDelMovimiento(impuesto.Campo, impuesto.Porcentaje.ToString(CultureInfo.InvariantCulture)))
            .ToList();
        if (!string.IsNullOrEmpty(partida.Observaciones))
        {
            datos.Add(new DatoDelMovimiento(CampoObservaciones, SeparadorDelNombre + partida.Observaciones));
        }

        return datos;
    }
}
