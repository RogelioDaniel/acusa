using System.Text.Json;
using Acusa.Contrato;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;
using Acusa.Sdk.Application.Sesion;
using Acusa.Sdk.Application.Simulado;
using Acusa.Sdk.Integration.Contpaqi;
using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

public sealed class ObservacionesDelMovimientoTests
{
    private const string Cliente = "PRUEBACS12";
    private const string Producto = "PRUEBAPR1";

    private sealed record Escenario(DocumentoGatewayEnMemoria Gateway, DocumentoService Documentos, Ejecutor Ejecutor);

    private static async Task<Escenario> CrearAsync()
    {
        var clientes = new ClienteGatewayEnMemoria();
        var productos = new ProductoGatewayEnMemoria();
        await clientes.CrearAsync(new NuevoCliente(Cliente, "PRUEBA CLIENTE"), default);
        await productos.CrearAsync(new NuevoProducto(Producto, "PRUEBA PRODUCTO", "PIEZA", 100m), default);
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        var politica = new PoliticaEscritura(true, true);
        var gateway = new DocumentoGatewayEnMemoria(clientes, productos);
        var documentos = new DocumentoService(gateway, sesion, politica);
        var ejecutor = new Ejecutor(new ClienteService(clientes, sesion, politica), new ProductoService(productos, sesion, politica), documentos);
        return new Escenario(gateway, documentos, ejecutor);
    }

    private static NuevoDocumento ConPartida(NuevaPartida partida) =>
        new("FAC", "A", Cliente, "PRUEBA DOC 1", [partida]);

    [Fact]
    public void DatosPorAsignar_ConObservaciones_LasEnviaEnCOBSERVAMOVSeparadasDelNombre()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 16m, Observaciones: "Campaña de diciembre");

        var datos = DatosDelMovimiento.PorAsignar(partida);

        Assert.Equal(
            [("CPORCENTAJEIMPUESTO1", "16"), ("COBSERVAMOV", " Campaña de diciembre")],
            datos.Select(dato => (dato.Campo, dato.Valor)));
    }

    [Fact]
    public void DatosPorAsignar_SinObservaciones_SoloLosImpuestos()
    {
        var partida = new NuevaPartida(Producto, 1, 100m, IvaPorcentaje: 0m);

        var datos = DatosDelMovimiento.PorAsignar(partida);

        var dato = Assert.Single(datos);
        Assert.Equal(("CPORCENTAJEIMPUESTO1", "0"), (dato.Campo, dato.Valor));
    }

    [Fact]
    public async Task Crear_ObservacionesConEspacios_LlegaRecortadas()
    {
        var escenario = await CrearAsync();

        var resultado = await escenario.Documentos.CrearAsync(ConPartida(new NuevaPartida(Producto, 1, 100m, Observaciones: "  Campaña de diciembre  ")), default);

        Assert.Equal(TipoResultadoCrear.Creado, resultado.Tipo);
        Assert.Equal("Campaña de diciembre", escenario.Gateway.UltimoCreado!.Partidas[0].Observaciones);
    }

    [Fact]
    public async Task Crear_ObservacionesEnBlanco_NoLasEnvia()
    {
        var escenario = await CrearAsync();

        await escenario.Documentos.CrearAsync(ConPartida(new NuevaPartida(Producto, 1, 100m, Observaciones: "   ")), default);

        Assert.Null(escenario.Gateway.UltimoCreado!.Partidas[0].Observaciones);
    }

    [Fact]
    public async Task Crear_ObservacionesMasLargasQueElLimite_EsInvalido()
    {
        var escenario = await CrearAsync();
        var largas = new string('A', PoliticaEscritura.LongitudMaximaObservacionesMovimiento + 1);

        var resultado = await escenario.Documentos.CrearAsync(ConPartida(new NuevaPartida(Producto, 1, 100m, Observaciones: largas)), default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
        Assert.Contains("observaciones de la partida 1", resultado.Mensaje);
    }

    [Fact]
    public async Task Ejecutar_DocumentoCrearConObservaciones_LasPasaALaPartida()
    {
        var escenario = await CrearAsync();
        var tarea = new TareaAsignada("t1", "documento.crear", "EMPRESA", JsonSerializer.SerializeToElement(new
        {
            concepto = "FAC",
            serie = "A",
            clienteCodigo = Cliente,
            referencia = "PRUEBA DOC 1",
            partidas = new[] { new { productoCodigo = Producto, unidades = 1, precio = 100, observaciones = "Campaña de diciembre" } },
        }));

        var resultado = await escenario.Ejecutor.EjecutarAsync(tarea, default);

        Assert.True(resultado.Exito, resultado.Error);
        Assert.Equal("Campaña de diciembre", escenario.Gateway.UltimoCreado!.Partidas[0].Observaciones);
    }
}
