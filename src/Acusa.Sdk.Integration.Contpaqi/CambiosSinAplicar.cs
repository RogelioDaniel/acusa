using System.Globalization;
using Acusa.Sdk.Application.Documentos;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>
/// Comercial puede responder 0 en <c>fGuardaMovimiento</c> y conservar el valor anterior de un campo (así pasó con CUNIDADES el
/// 2026-12-17). Se compara lo pedido con lo que quedó guardado para no informar un cambio que no se hizo.
/// </summary>
internal static class CambiosSinAplicar
{
    private const decimal Tolerancia = 0.0001m;

    public static string? Revisar(CambiosMovimiento cambios, Movimiento guardado)
    {
        var sinAplicar = new List<string>();
        Comparar(sinAplicar, "unidades", cambios.Unidades, guardado.Unidades);
        Comparar(sinAplicar, "precio", cambios.Precio, guardado.Precio);
        Comparar(sinAplicar, "ivaPorcentaje", cambios.IvaPorcentaje, guardado.IvaPorcentaje);
        Comparar(sinAplicar, "iepsPorcentaje", cambios.IepsPorcentaje, guardado.IepsPorcentaje);
        Comparar(sinAplicar, "retencionIvaPorcentaje", cambios.RetencionIvaPorcentaje, guardado.RetencionIvaPorcentaje);
        if (sinAplicar.Count == 0)
        {
            return null;
        }

        return $"CONTPAQi Comercial guardó el movimiento {guardado.Id} sin aplicar {string.Join(", ", sinAplicar)}. Revise el movimiento en Comercial antes de reintentar.";
    }

    private static void Comparar(List<string> sinAplicar, string nombre, decimal? pedido, decimal guardado)
    {
        if (pedido is not { } valor)
        {
            return;
        }

        if (Math.Abs(valor - guardado) <= Tolerancia)
        {
            return;
        }

        sinAplicar.Add($"{nombre} (se pidió {Texto(valor)} y quedó {Texto(guardado)})");
    }

    private static string Texto(decimal valor) => valor.ToString("0.######", CultureInfo.InvariantCulture);
}
