using Acusa.Orquestador.Catalogos;

namespace Acusa.Sdk.Tests;

/// <summary>Catálogo c_ClaveProdServ del SAT incrustado en Central (catCFDI de CFDI 4.0).</summary>
public sealed class CatalogoProductosServiciosSatTests
{
    private static readonly DateOnly Hoy = new(2026, 12, 17);

    [Fact]
    public void El_catalogo_trae_todas_las_claves_de_producto_y_servicio()
    {
        Assert.True(CatalogoProductosServiciosSat.Total > 50_000);
    }

    [Theory]
    [InlineData("01010101")]
    [InlineData("84111506")]
    [InlineData("81112200")]
    [InlineData("43232408")]
    [InlineData("72151500")]
    public void Una_clave_del_catalogo_esta_vigente(string clave)
    {
        Assert.True(CatalogoProductosServiciosSat.EstaVigente(clave, Hoy));
    }

    [Theory]
    [InlineData("99999999")]
    [InlineData("00000000")]
    [InlineData("8411150")]
    public void Una_clave_que_no_esta_en_el_catalogo_no_es_vigente(string clave)
    {
        Assert.False(CatalogoProductosServiciosSat.EstaVigente(clave, Hoy));
    }

    [Fact]
    public void Una_clave_antes_del_inicio_de_su_vigencia_no_es_vigente()
    {
        Assert.False(CatalogoProductosServiciosSat.EstaVigente("84111506", new DateOnly(2021, 12, 31)));
    }
}
