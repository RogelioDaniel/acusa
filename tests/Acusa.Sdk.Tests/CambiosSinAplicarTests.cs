using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Integration.Contpaqi;

namespace Acusa.Sdk.Tests;

public class CambiosSinAplicarTests
{
    private static Movimiento Guardado(decimal unidades = 2m, decimal precio = 10m, decimal ivaPorcentaje = 16m) =>
        new(121, 1, "PRODUCTO", unidades, precio, unidades * precio, 0m, ivaPorcentaje, 0m, 0m, 0m, 0m, 0m, 0m, null);

    [Fact]
    public void Revisar_UnidadesGuardadasComoSePidieron_NoReportaNada()
    {
        var cambios = new CambiosMovimiento(Unidades: 3m);

        var mensaje = CambiosSinAplicar.Revisar(cambios, Guardado(unidades: 3.000000m));

        Assert.Null(mensaje);
    }

    [Fact]
    public void Revisar_ComercialConservaLasUnidadesAnteriores_ReportaLoPedidoYLoGuardado()
    {
        var cambios = new CambiosMovimiento(Unidades: 3m);

        var mensaje = CambiosSinAplicar.Revisar(cambios, Guardado(unidades: 2m));

        Assert.Equal("CONTPAQi Comercial guardó el movimiento 121 sin aplicar unidades (se pidió 3 y quedó 2). Revise el movimiento en Comercial antes de reintentar.", mensaje);
    }

    [Fact]
    public void Revisar_CampoQueNoSePidio_NoSeCompara()
    {
        var cambios = new CambiosMovimiento(Precio: 12.5m);

        var mensaje = CambiosSinAplicar.Revisar(cambios, Guardado(unidades: 7m, precio: 12.5m));

        Assert.Null(mensaje);
    }

    [Fact]
    public void Revisar_PrecioEIvaSinAplicar_ReportaAmbos()
    {
        var cambios = new CambiosMovimiento(Precio: 12.5m, IvaPorcentaje: 0m);

        var mensaje = CambiosSinAplicar.Revisar(cambios, Guardado());

        Assert.Contains("precio (se pidió 12.5 y quedó 10)", mensaje);
        Assert.Contains("ivaPorcentaje (se pidió 0 y quedó 16)", mensaje);
    }
}
