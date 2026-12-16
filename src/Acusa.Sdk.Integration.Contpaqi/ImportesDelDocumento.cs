using System.Globalization;
using Acusa.Sdk.Application.Documentos;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>Importes con los que quedó el documento en CONTPAQi Comercial. Vacío: no se pudo leer.</summary>
internal sealed record ImportesGuardados(decimal? Subtotal, decimal? Iva, decimal? Ieps, decimal? RetencionIva);

/// <summary>Decimales con los que la empresa guarda las cantidades y los precios. Vacío: no se pudo leer.</summary>
internal sealed record DecimalesDeLaEmpresa(int? Unidades, int? Precio);

/// <summary>Compara lo que se pidió facturar con lo que guardó CONTPAQi Comercial.</summary>
internal static class ImportesDelDocumento
{
    private const decimal CentavoPorPartida = 0.01m;
    private const decimal MedioCentavo = 0.005m;
    private const int Decimales = 2;

    private const int MaximoDecimales = 28;

    /// <summary>Calcula el subtotal como lo hará Comercial, para rechazar la diferencia antes de crear el documento.</summary>
    public static string? DiferenciaPorRedondeo(IReadOnlyList<NuevaPartida> partidas, DecimalesDeLaEmpresa decimales)
    {
        var redondeadas = partidas
            .Select(partida => partida with
            {
                Unidades = RedondearA(partida.Unidades, decimales.Unidades),
                Precio = RedondearA(partida.Precio, decimales.Precio),
            })
            .ToList();
        return Diferencia(partidas, new ImportesGuardados(redondeadas.Sum(Importe), null, null, null));
    }

    public static string? Diferencia(IReadOnlyList<NuevaPartida> partidas, ImportesGuardados guardados)
    {
        var tolerancia = partidas.Count * CentavoPorPartida + MedioCentavo;
        if (partidas.Any(partida => partida.Precio <= 0m))
        {
            return null;
        }

        var subtotal = partidas.Sum(Importe);
        if (guardados.Subtotal is { } subtotalGuardado && Math.Abs(subtotalGuardado - subtotal) > tolerancia)
        {
            return $"Se pidió un subtotal de {Texto(subtotal)} y CONTPAQi Comercial calculó {Texto(subtotalGuardado)}. Comercial redondea las cantidades y los precios a los decimales configurados en la empresa: envíelos con esos decimales o auméntelos en Comercial.";
        }

        var llevaIeps = partidas.Any(partida => partida.IepsPorcentaje > 0m);
        return DiferenciaDeImpuesto("IVA", partidas, partida => partida.IvaPorcentaje, guardados.Iva, tolerancia, puedeSerMayor: llevaIeps)
            ?? DiferenciaDeImpuesto("IEPS", partidas, partida => partida.IepsPorcentaje, guardados.Ieps, tolerancia, puedeSerMayor: false)
            ?? DiferenciaDeImpuesto("retención de IVA", partidas, partida => partida.RetencionIvaPorcentaje, guardados.RetencionIva, tolerancia, puedeSerMayor: false);
    }

    /// <summary>
    /// Un importe menor al pedido no es diferencia salvo que sea cero: el cliente puede tener un descuento en Comercial. El IVA puede ser
    /// mayor cuando hay IEPS, porque se calcula también sobre él.
    /// </summary>
    private static string? DiferenciaDeImpuesto(
        string nombre,
        IReadOnlyList<NuevaPartida> partidas,
        Func<NuevaPartida, decimal?> porcentajeDe,
        decimal? guardado,
        decimal tolerancia,
        bool puedeSerMayor)
    {
        if (guardado is not { } importeGuardado || partidas.Any(partida => porcentajeDe(partida) is null))
        {
            return null;
        }

        var pedido = partidas.Sum(partida => Redondear(Importe(partida) * porcentajeDe(partida)!.Value / 100m));
        var noSeAplico = importeGuardado == 0m && pedido > tolerancia;
        var esMayor = !puedeSerMayor && importeGuardado > pedido + tolerancia;
        if (!noSeAplico && !esMayor)
        {
            return null;
        }

        return $"Se pidió {nombre} por {Texto(pedido)} y CONTPAQi Comercial calculó {Texto(importeGuardado)}. Revise los impuestos del concepto y del producto en Comercial.";
    }

    private static decimal RedondearA(decimal valor, int? decimales)
    {
        if (decimales is not (>= 0 and <= MaximoDecimales))
        {
            return valor;
        }

        return Math.Round(valor, decimales.Value, MidpointRounding.AwayFromZero);
    }

    private static decimal Importe(NuevaPartida partida) => Redondear(partida.Unidades * partida.Precio);

    private static decimal Redondear(decimal importe) => Math.Round(importe, Decimales, MidpointRounding.AwayFromZero);

    private static string Texto(decimal importe) => importe.ToString("0.00", CultureInfo.InvariantCulture);
}
