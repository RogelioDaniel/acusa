using Acusa.Sdk.Integration.Contpaqi;

namespace Acusa.Sdk.Tests;

public sealed class ImporteConImpuestoTests
{
    private const decimal Iva = 16m;

    [Fact]
    public void NetoParaTotal_SinImpuesto_RegresaElMismoImporte()
    {
        var neto = ImporteConImpuesto.NetoParaTotal(116m, 0m);

        Assert.Equal(116m, neto);
    }

    [Theory]
    [InlineData(11.60, 10.00)]
    [InlineData(50.00, 43.10)]
    [InlineData(16.00, 13.79)]
    [InlineData(116.00, 100.00)]
    public void NetoParaTotal_ConIva_ElTotalDelDocumentoEsElImporte(decimal total, decimal netoEsperado)
    {
        var neto = ImporteConImpuesto.NetoParaTotal(total, Iva);

        Assert.Equal(netoEsperado, neto);
        Assert.Equal(total, ImporteConImpuesto.TotalConImpuesto(neto, Iva));
    }

    [Fact]
    public void NetoParaTotal_TotalSinNetoExacto_DaUnCentavoMasYNuncaMenos()
    {
        var neto = ImporteConImpuesto.NetoParaTotal(0.04m, Iva);

        Assert.Equal(0.05m, ImporteConImpuesto.TotalConImpuesto(neto, Iva));
    }

    [Fact]
    public void NetoParaTotal_CualquierTotalHastaMilPesos_QuedaIgualOUnCentavoArriba()
    {
        var totalesFuera = new List<decimal>();
        for (var centavos = 1; centavos <= 100_000; centavos++)
        {
            var total = centavos / 100m;
            var diferencia = ImporteConImpuesto.TotalConImpuesto(ImporteConImpuesto.NetoParaTotal(total, Iva), Iva) - total;
            if (diferencia < 0m || diferencia > ImporteConImpuesto.Centavo)
            {
                totalesFuera.Add(total);
            }
        }

        Assert.Empty(totalesFuera);
    }
}
