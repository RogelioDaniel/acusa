using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Sesion;
using Acusa.Sdk.Application.Simulado;

namespace Acusa.Sdk.Tests;

public class ClienteServiceTests
{
    private static ClienteService Crear(bool escritura = true, bool sesionLista = true, ClienteGatewayEnMemoria? gateway = null)
    {
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        if (sesionLista)
        {
            sesion.Iniciar();
        }

        return new ClienteService(
            gateway ?? new ClienteGatewayEnMemoria(),
            sesion,
            new PoliticaEscritura(escritura));
    }

    [Fact]
    public async Task Crear_con_datos_validos_devuelve_el_cliente_leido()
    {
        var servicio = Crear();

        var r = await servicio.CrearAsync(new NuevoCliente("pruebacs12", "  PRUEBA API CS-11 SDK "), default);

        Assert.Equal(TipoResultadoCrear.Creado, r.Tipo);
        Assert.Equal("PRUEBACS12", r.Cliente!.Codigo);
        Assert.Equal("PRUEBA API CS-11 SDK", r.Cliente.RazonSocial);
        Assert.Equal(1, r.Cliente.ListaPrecios);
        Assert.Null(r.Cliente.Rfc);
    }

    [Fact]
    public async Task Crear_rechaza_toda_escritura_cuando_esta_deshabilitada()
    {
        var servicio = Crear(escritura: false);

        var r = await servicio.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA X"), default);

        Assert.Equal(TipoResultadoCrear.Invalido, r.Tipo);
        Assert.Contains("deshabilitada", r.Mensaje);
    }

    [Fact]
    public async Task Crear_no_pisa_un_cliente_existente()
    {
        var servicio = Crear();
        await servicio.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA UNO"), default);

        var r = await servicio.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA DOS"), default);

        Assert.Equal(TipoResultadoCrear.YaExiste, r.Tipo);
        var actual = await servicio.ObtenerAsync("PRUEBACS12", default);
        Assert.Equal("PRUEBA UNO", actual!.RazonSocial);
    }

    [Fact]
    public async Task Obtener_devuelve_null_si_no_existe_y_normaliza_el_codigo()
    {
        var servicio = Crear();
        await servicio.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA UNO"), default);

        Assert.NotNull(await servicio.ObtenerAsync(" pruebacs12 ", default));
        Assert.Null(await servicio.ObtenerAsync("NOEXISTE", default));
    }

    [Fact]
    public async Task Sin_sesion_lista_no_se_lee_ni_se_escribe()
    {
        var servicio = Crear(sesionLista: false);

        await Assert.ThrowsAsync<SdkNoListoException>(() => servicio.ObtenerAsync("PRUEBACS12", default));
        await Assert.ThrowsAsync<SdkNoListoException>(
            () => servicio.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA UNO"), default));
    }

    [Fact]
    public async Task Una_solicitud_invalida_se_rechaza_antes_de_pedir_la_sesion()
    {
        var servicio = Crear(sesionLista: false);

        var r = await servicio.CrearAsync(new NuevoCliente("CLI-001", "REAL"), default);

        Assert.Equal(TipoResultadoCrear.Invalido, r.Tipo);
    }

    private static Direccion Envio(string calle) =>
        new("PRUEBADIR1", 1, calle, null, null, null, "64000", null, null, null, "México");

    private static async Task<ClienteService> ConClienteAsync()
    {
        var servicio = Crear();
        await servicio.CrearAsync(new NuevoCliente("PRUEBADIR1", "CLIENTE CON VARIAS DIRECCIONES"), default);
        await servicio.GuardarDireccionAsync(new Direccion("PRUEBADIR1", 0, null, null, null, null, "06600", null, null, null, "México"), default);
        return servicio;
    }

    [Fact]
    public async Task AgregarDireccion_DosDeEnvio_ListarDevuelveLasTresConId()
    {
        var servicio = await ConClienteAsync();

        var primera = await servicio.AgregarDireccionAsync(Envio("Av. Constitución 200"), default);
        var segunda = await servicio.AgregarDireccionAsync(Envio("Calle Hidalgo 15"), default);
        var direcciones = await servicio.ListarDireccionesAsync("PRUEBADIR1", default);

        Assert.Equal(TipoResultadoDireccion.Guardada, segunda.Tipo);
        Assert.NotEqual(primera.Direccion!.IdDireccion, segunda.Direccion!.IdDireccion);
        Assert.Equal(3, direcciones!.Count);
        Assert.All(direcciones, direccion => Assert.NotNull(direccion.IdDireccion));
    }

    [Fact]
    public async Task AgregarDireccion_Fiscal_SeRechaza()
    {
        var servicio = await ConClienteAsync();

        var r = await servicio.AgregarDireccionAsync(Envio("Calle Hidalgo 15") with { Tipo = 0 }, default);

        Assert.Equal(TipoResultadoDireccion.Invalido, r.Tipo);
        Assert.Contains("fiscal es uno por cliente", r.Mensaje);
    }

    [Fact]
    public async Task ActualizarDireccion_PorId_SoloCambiaEsaDireccion()
    {
        var servicio = await ConClienteAsync();
        var primera = await servicio.AgregarDireccionAsync(Envio("Av. Constitución 200"), default);
        var segunda = await servicio.AgregarDireccionAsync(Envio("Calle Hidalgo 15"), default);

        var r = await servicio.ActualizarDireccionAsync(Envio("Calle Juárez 8") with { IdDireccion = segunda.Direccion!.IdDireccion }, default);
        var direcciones = await servicio.ListarDireccionesAsync("PRUEBADIR1", default);

        Assert.Equal(TipoResultadoDireccion.Guardada, r.Tipo);
        Assert.Equal("Av. Constitución 200", direcciones!.Single(direccion => direccion.IdDireccion == primera.Direccion!.IdDireccion).Calle);
        Assert.Equal("Calle Juárez 8", direcciones.Single(direccion => direccion.IdDireccion == segunda.Direccion.IdDireccion).Calle);
    }

    [Fact]
    public async Task ActualizarDireccion_SinId_SeRechaza()
    {
        var servicio = await ConClienteAsync();

        var r = await servicio.ActualizarDireccionAsync(Envio("Calle Juárez 8"), default);

        Assert.Equal(TipoResultadoDireccion.Invalido, r.Tipo);
    }

    [Fact]
    public async Task ListarDirecciones_ClienteInexistente_DevuelveNulo()
    {
        var servicio = Crear();

        var direcciones = await servicio.ListarDireccionesAsync("NOEXISTE", default);

        Assert.Null(direcciones);
    }
}
