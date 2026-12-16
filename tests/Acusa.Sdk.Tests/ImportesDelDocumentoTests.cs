using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Integration.Contpaqi;

namespace Acusa.Sdk.Tests;

public sealed class ImportesDelDocumentoTests
{
    private const string Producto = "PRUEBAPR1";

    [Fact]
    public void PorAsignar_IvaEnCero_SeEnvia()
    {
        var asignados = ImpuestosDelMovimiento.PorAsignar(new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 0m));

        var asignado = Assert.Single(asignados);
        Assert.Equal("CPORCENTAJEIMPUESTO1", asignado.Campo);
        Assert.Equal(0m, asignado.Porcentaje);
    }

    [Fact]
    public void PorAsignar_SinImpuestos_NoEnviaNinguno()
    {
        Assert.Empty(ImpuestosDelMovimiento.PorAsignar(new NuevaPartida(Producto, 1, 100m)));
    }

    [Fact]
    public void PorAsignar_LosTresImpuestos_CadaUnoVaEnSuCampo()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, RetencionIvaPorcentaje: 10.6667m, IepsPorcentaje: 8m);

        var asignados = ImpuestosDelMovimiento.PorAsignar(partida);

        Assert.Equal(
            [("CPORCENTAJEIMPUESTO1", 16m), ("CPORCENTAJEIMPUESTO2", 8m), ("CPORCENTAJERETENCION2", 10.6667m)],
            asignados.Select(asignado => (asignado.Campo, asignado.Porcentaje)));
    }

    [Fact]
    public void SinUsoEnElConcepto_IepsPedidoYApagado_DiceCualImpuestoYQueConcepto()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, IepsPorcentaje: 8m);

        var problema = ImpuestosDelMovimiento.SinUsoEnElConcepto([partida], "5", campo => campo == "CUSAIMPUESTO2" ? "1" : "2");

        Assert.NotNull(problema);
        Assert.Contains("IEPS", problema);
        Assert.Contains("concepto 5", problema);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("")]
    public void SinUsoEnElConcepto_ImpuestoActivoOSinLectura_NoHayProblema(string uso)
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, RetencionIvaPorcentaje: 10.6667m);

        Assert.Null(ImpuestosDelMovimiento.SinUsoEnElConcepto([partida], "5", _ => uso));
    }

    [Fact]
    public void SinUsoEnElConcepto_ImpuestosEnCero_NoLosRevisa()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 0m, RetencionIvaPorcentaje: 0m, IepsPorcentaje: 0m);

        Assert.Null(ImpuestosDelMovimiento.SinUsoEnElConcepto([partida], "5", _ => "1"));
    }

    [Fact]
    public void Diferencia_TodoComoSePidio_NoHayDiferencia()
    {
        var partidas = new[]
        {
            new NuevaPartida(Producto, 2, 100m, IvaPorcentaje: 16m),
            new NuevaPartida(Producto, 1.5m, 250.5m, IvaPorcentaje: 0m),
        };

        Assert.Null(ImportesDelDocumento.Diferencia(partidas, new ImportesGuardados(575.75m, 32m, 0m, 0m)));
    }

    [Fact]
    public void Diferencia_IvaCeroYComercialAplicaDieciseis_LoDice()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 0m);

        var diferencia = ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(100m, 16m, 0m, 0m));

        Assert.NotNull(diferencia);
        Assert.Contains("IVA", diferencia);
    }

    [Fact]
    public void Diferencia_SinIvaEnLaPeticion_AceptaElDeComercial()
    {
        var partida = new NuevaPartida(Producto, 1, 100m);

        Assert.Null(ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(100m, 16m, 0m, 0m)));
    }

    [Fact]
    public void Diferencia_IepsQueComercialNoAplico_LoDice()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, IepsPorcentaje: 8m);

        var diferencia = ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(100m, 16m, 0m, 0m));

        Assert.NotNull(diferencia);
        Assert.Contains("IEPS", diferencia);
    }

    [Fact]
    public void Diferencia_IvaCalculadoSobreElIeps_NoEsDiferencia()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, IepsPorcentaje: 8m);

        Assert.Null(ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(100m, 17.28m, 8m, 0m)));
    }

    [Fact]
    public void Diferencia_RetencionQueComercialNoAplico_LoDice()
    {
        var partida = new NuevaPartida(Producto, 1, 1000m, IvaPorcentaje: 16m, RetencionIvaPorcentaje: 10.6667m);

        var diferencia = ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(1000m, 160m, 0m, 0m));

        Assert.NotNull(diferencia);
        Assert.Contains("retención de IVA", diferencia);
    }

    [Fact]
    public void Diferencia_DescuentoDelCliente_NoEsDiferencia()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m);

        Assert.Null(ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(100m, 14.4m, 0m, 0m)));
    }

    [Fact]
    public void Diferencia_CantidadRedondeadaPorComercial_DiceLosDosSubtotales()
    {
        var partida = new NuevaPartida(Producto, 3.333m, 33.33m, IvaPorcentaje: 16m);

        var diferencia = ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(110.99m, 17.76m, 0m, 0m));

        Assert.NotNull(diferencia);
        Assert.Contains("111.09", diferencia);
        Assert.Contains("110.99", diferencia);
    }

    [Fact]
    public void DiferenciaPorRedondeo_CantidadConMasDecimalesQueLaEmpresa_DiceLosDosSubtotales()
    {
        var partida = new NuevaPartida(Producto, 3.333m, 33.33m, IvaPorcentaje: 16m);

        var diferencia = ImportesDelDocumento.DiferenciaPorRedondeo([partida], new DecimalesDeLaEmpresa(2, 2));

        Assert.NotNull(diferencia);
        Assert.Contains("111.09", diferencia);
        Assert.Contains("110.99", diferencia);
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(null, null)]
    [InlineData(-1, 99)]
    public void DiferenciaPorRedondeo_LaEmpresaConservaLosDecimalesONoSeSabe_NoHayDiferencia(int? unidades, int? precio)
    {
        var partida = new NuevaPartida(Producto, 3.333m, 33.33m, IvaPorcentaje: 16m);

        Assert.Null(ImportesDelDocumento.DiferenciaPorRedondeo([partida], new DecimalesDeLaEmpresa(unidades, precio)));
    }

    [Fact]
    public void DiferenciaPorRedondeo_PrecioConCuatroDecimalesYMuchasUnidades_LoDice()
    {
        var partida = new NuevaPartida(Producto, 100m, 4.3103m, IvaPorcentaje: 16m);

        Assert.NotNull(ImportesDelDocumento.DiferenciaPorRedondeo([partida], new DecimalesDeLaEmpresa(2, 2)));
        Assert.Null(ImportesDelDocumento.DiferenciaPorRedondeo([partida with { Unidades = 1m }], new DecimalesDeLaEmpresa(2, 2)));
    }

    [Fact]
    public void Diferencia_UnCentavoPorPartida_SeTolera()
    {
        var partida = new NuevaPartida(Producto, 1, 4.3103m, IvaPorcentaje: 16m);

        Assert.Null(ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(4.31m, 0.69m, 0m, 0m)));
    }

    [Fact]
    public void Diferencia_PartidaSinPrecio_NoComparaElSubtotal()
    {
        var partida = new NuevaPartida(Producto, 1, 0m, IvaPorcentaje: 16m);

        Assert.Null(ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(250.5m, 40.08m, 0m, 0m)));
    }

    [Fact]
    public void Diferencia_ImportesQueNoSePudieronLeer_NoBloquean()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, RetencionIvaPorcentaje: 4m, IepsPorcentaje: 8m);

        Assert.Null(ImportesDelDocumento.Diferencia([partida], new ImportesGuardados(null, null, null, null)));
    }
}
