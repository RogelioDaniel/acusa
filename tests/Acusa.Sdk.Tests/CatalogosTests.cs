using System.Text.Json;
using Acusa.Contrato;
using Acusa.Sdk.Application;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;
using Acusa.Sdk.Application.Sesion;
using Acusa.Sdk.Application.Simulado;
using Acusa.Sdk.Integration.Contpaqi;
using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

/// <summary>Listado de clientes y productos: el recorrido del catálogo en el SDK y la orden del worker.</summary>
public class CatalogosTests
{
    private const int FinDeArchivo = 1;

    /// <summary>Imita fPosPrimer y fPosSiguiente sobre una lista de ids, con la forma de terminar que se le indique.</summary>
    private sealed class CatalogoSimulado(int[] ids, string alTerminar)
    {
        private int _posicion = -1;

        public int Lecturas { get; private set; }

        public int Primero()
        {
            if (ids.Length == 0)
            {
                return FinDeArchivo;
            }

            _posicion = 0;
            return 0;
        }

        public int Siguiente()
        {
            if (_posicion < ids.Length - 1)
            {
                _posicion++;
                return 0;
            }

            if (alTerminar == "codigo")
            {
                return FinDeArchivo;
            }

            if (alTerminar == "cero")
            {
                _posicion = ids.Length;
            }

            return 0;
        }

        public int IdActual()
        {
            if (_posicion >= ids.Length)
            {
                return 0;
            }

            return ids[_posicion];
        }

        public int Leer()
        {
            Lecturas++;
            return IdActual();
        }
    }

    private static PaginaDeCatalogo<int> Recorrer(CatalogoSimulado catalogo, int pagina, int porPagina, Func<int, bool>? incluir = null) =>
        RecorridoDeCatalogo.Pagina(
            pagina, porPagina, catalogo.Primero, catalogo.Siguiente, catalogo.IdActual, () => (incluir ?? (_ => true))(catalogo.IdActual()), catalogo.Leer);

    [Theory]
    [InlineData("codigo")]
    [InlineData("repite")]
    [InlineData("cero")]
    public void Pagina_CualquierFormaDeTerminar_LeeCadaRegistroUnaVez(string alTerminar)
    {
        var catalogo = new CatalogoSimulado([11, 12, 13], alTerminar);

        var pagina = Recorrer(catalogo, 1, 10);

        Assert.Equal([11, 12, 13], pagina.Elementos);
        Assert.Equal(3, pagina.Total);
    }

    [Theory]
    [InlineData("codigo")]
    [InlineData("repite")]
    [InlineData("cero")]
    public void Pagina_PrimerRegistroConIdCero_LoSaltaYLeeLosDemas(string alTerminar)
    {
        var catalogo = new CatalogoSimulado([0, 11, 12, 13], alTerminar);

        var pagina = Recorrer(catalogo, 1, 10);

        Assert.Equal([11, 12, 13], pagina.Elementos);
        Assert.Equal(3, pagina.Total);
    }

    [Fact]
    public void Pagina_SoloElRegistroConIdCero_DevuelveCeroSinLeer()
    {
        var catalogo = new CatalogoSimulado([0], "cero");

        var pagina = Recorrer(catalogo, 1, 10);

        Assert.Empty(pagina.Elementos);
        Assert.Equal(0, pagina.Total);
        Assert.Equal(0, catalogo.Lecturas);
    }

    [Fact]
    public void Pagina_CatalogoVacio_DevuelveCeroSinLeer()
    {
        var catalogo = new CatalogoSimulado([], "codigo");

        var pagina = Recorrer(catalogo, 1, 10);

        Assert.Empty(pagina.Elementos);
        Assert.Equal(0, pagina.Total);
    }

    [Fact]
    public void Pagina_SegundaPagina_SoloLeeLosRegistrosDeEsaPagina()
    {
        var catalogo = new CatalogoSimulado([1, 2, 3, 4, 5], "codigo");

        var pagina = Recorrer(catalogo, 2, 2);

        Assert.Equal([3, 4], pagina.Elementos);
        Assert.Equal(5, pagina.Total);
        Assert.Equal(2, catalogo.Lecturas);
    }

    [Fact]
    public void Pagina_ConFiltro_CuentaYPaginaSoloLosIncluidos()
    {
        var catalogo = new CatalogoSimulado([1, 2, 3, 4, 5, 6], "codigo");

        var pagina = Recorrer(catalogo, 2, 2, id => id % 2 == 0);

        Assert.Equal([6], pagina.Elementos);
        Assert.Equal(3, pagina.Total);
    }

    [Fact]
    public void Pagina_MasAllaDelFinal_DevuelveVaciaConElTotal()
    {
        var catalogo = new CatalogoSimulado([1, 2], "codigo");

        var pagina = Recorrer(catalogo, 5, 10);

        Assert.Empty(pagina.Elementos);
        Assert.Equal(2, pagina.Total);
    }

    private sealed record Escenario(ClienteGatewayEnMemoria Clientes, ProductoGatewayEnMemoria Productos, Ejecutor Ejecutor);

    private static Escenario Crear()
    {
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        var politica = new PoliticaEscritura(true, true);
        var clientes = new ClienteGatewayEnMemoria();
        var productos = new ProductoGatewayEnMemoria();
        var ejecutor = new Ejecutor(
            new ClienteService(clientes, sesion, politica),
            new ProductoService(productos, sesion, politica),
            new DocumentoService(new DocumentoGatewayEnMemoria(clientes, productos), sesion, politica));
        return new Escenario(clientes, productos, ejecutor);
    }

    private static TareaAsignada Tarea(string tipo, object payload) =>
        new("t1", tipo, "EMPRESA", JsonSerializer.SerializeToElement(payload));

    [Fact]
    public async Task ClientesLeer_ConProveedor_LoDejaFuera()
    {
        var escenario = Crear();
        await escenario.Clientes.CrearAsync(new NuevoCliente("C1", "CLIENTE", "XAXX010101000", 1), default);
        await escenario.Clientes.CrearAsync(new NuevoCliente("C2", "CLIENTE PROVEEDOR", "XAXX010101000", 2), default);
        await escenario.Clientes.CrearAsync(new NuevoCliente("P1", "PROVEEDOR", "XAXX010101000", 3), default);

        var resultado = await escenario.Ejecutor.EjecutarAsync(Tarea(Operaciones.ClientesLeer, new { }), default);

        Assert.True(resultado.Exito);
        Assert.Equal(2, resultado.Datos!.Value.GetProperty("total").GetInt32());
        var codigos = resultado.Datos.Value.GetProperty("elementos").EnumerateArray().Select(cliente => cliente.GetProperty("codigo").GetString());
        Assert.Equal(["C1", "C2"], codigos);
    }

    [Fact]
    public async Task ProductosLeer_SegundaPagina_DevuelveLosSiguientes()
    {
        var escenario = Crear();
        foreach (var codigo in new[] { "P1", "P2", "P3" })
        {
            await escenario.Productos.CrearAsync(new NuevoProducto(codigo, $"PRODUCTO {codigo}", "PIEZA", 10m), default);
        }

        var resultado = await escenario.Ejecutor.EjecutarAsync(Tarea(Operaciones.ProductosLeer, new { pagina = 2, porPagina = 2 }), default);

        var pagina = resultado.Datos!.Value;
        Assert.Equal(2, pagina.GetProperty("pagina").GetInt32());
        Assert.Equal(3, pagina.GetProperty("total").GetInt32());
        Assert.Equal("P3", Assert.Single(pagina.GetProperty("elementos").EnumerateArray()).GetProperty("codigo").GetString());
    }

    [Theory]
    [InlineData(0, 10)]
    [InlineData(1, 0)]
    [InlineData(1, 501)]
    public async Task ClientesLeer_PaginaFueraDeRango_FallaConMensajeClaro(int pagina, int porPagina)
    {
        var escenario = Crear();

        var resultado = await escenario.Ejecutor.EjecutarAsync(Tarea(Operaciones.ClientesLeer, new { pagina, porPagina }), default);

        Assert.False(resultado.Exito);
        Assert.Contains("porPagina de 1 a 500", resultado.Error);
    }

    [Fact]
    public void Operaciones_DeCatalogo_SonLecturasQueElWorkerImplementa()
    {
        Assert.True(Operaciones.EsLectura(Operaciones.ClientesLeer));
        Assert.True(Operaciones.EsLectura(Operaciones.ProductosLeer));
        Assert.Contains(Operaciones.ClientesLeer, Operaciones.ImplementadasPorElWorker);
        Assert.Contains(Operaciones.ProductosLeer, Operaciones.ImplementadasPorElWorker);
    }
}
