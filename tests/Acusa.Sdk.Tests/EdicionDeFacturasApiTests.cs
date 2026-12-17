using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acusa.Contrato;
using Acusa.Orquestador;
using Acusa.Orquestador.Facturacion;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;
using Acusa.Sdk.Application.Simulado;
using Acusa.Sdk.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Acusa.Sdk.Tests;

/// <summary>
/// Rutas de Central para editar facturas sin timbrar, con el worker en modo simulado detrás: las órdenes pasan por el mismo
/// <see cref="Ejecutor"/> que en producción, con los gateways en memoria.
/// </summary>
public sealed class EdicionDeFacturasApiTests : IDisposable
{
    private sealed class WorkerEnMemoria(Ejecutor ejecutor) : IEjecutorOrdenes
    {
        private int _tareas;

        public HashSet<string> OperacionesNoImplementadas { get; } = [];

        public List<string> Tipos { get; } = [];

        public async Task<ResultadoOrden> EjecutarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct)
        {
            Tipos.Add(tipo);
            var tareaId = $"tarea{Interlocked.Increment(ref _tareas)}";
            if (OperacionesNoImplementadas.Contains(tipo))
            {
                return new ResultadoOrden(false, null, $"Este worker no implementa '{tipo}'.", null, false, tareaId);
            }

            var tarea = new TareaAsignada(tareaId, tipo, empresa, JsonSerializer.SerializeToElement(payload));
            var resultado = await ejecutor.EjecutarAsync(tarea, ct);
            return new ResultadoOrden(resultado.Exito, resultado.Datos, resultado.Error, resultado.CodigoSdk, false, tareaId);
        }

        public Task<ResultadoOrden> EncolarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct) =>
            throw new NotSupportedException("Las pruebas de edición no encolan órdenes.");
    }

    private readonly string _base = Path.Combine(Path.GetTempPath(), $"acusa-edicion-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Acusa.Orquestador.Seguridad> _fabrica;
    private readonly WorkerEnMemoria _worker;
    private readonly DocumentoGatewayEnMemoria _documentos;
    private readonly DocumentoService _servicioDocumentos;
    private readonly HttpClient _http;
    private readonly long _empresa;

    public EdicionDeFacturasApiTests()
    {
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        var politica = new PoliticaEscritura(true, true, true);
        var clientes = new ClienteGatewayEnMemoria();
        var productos = new ProductoGatewayEnMemoria();
        clientes.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA CLIENTE"), default).GetAwaiter().GetResult();
        productos.CrearAsync(new NuevoProducto("PRUEBAPR1", "PRUEBA PRODUCTO", "PIEZA", 100m), default).GetAwaiter().GetResult();
        productos.CrearAsync(new NuevoProducto("PRUEBAPR2", "OTRO PRODUCTO", "PIEZA", 50m), default).GetAwaiter().GetResult();
        _documentos = new DocumentoGatewayEnMemoria(clientes, productos);
        _servicioDocumentos = new DocumentoService(_documentos, sesion, politica);
        _worker = new WorkerEnMemoria(new Ejecutor(
            new ClienteService(clientes, sesion, politica), new ProductoService(productos, sesion, politica), _servicioDocumentos));

        _fabrica = new WebApplicationFactory<Acusa.Orquestador.Seguridad>().WithWebHostBuilder(constructor =>
        {
            constructor.UseSetting("Orquestador:BaseDatos", _base);
            constructor.UseSetting("Orquestador:SecretoJwt", "secreto-de-prueba-con-mas-de-32-caracteres!!");
            constructor.UseSetting("Orquestador:ClaveAdmin", "clave-admin-de-prueba-16+");
            constructor.ConfigureTestServices(servicios => servicios.AddSingleton<IEjecutorOrdenes>(_worker));
        });
        _http = _fabrica.CreateClient();
        var almacen = _fabrica.Services.GetRequiredService<Almacen>();
        var clienteId = almacen.CrearCliente("Cliente de prueba");
        almacen.AgregarEmpresa(clienteId, "EMPRESA1");
        _empresa = almacen.EmpresasConId(clienteId).Single().Id;
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", almacen.CrearLlave(clienteId, Roles.Api, "prueba"));
    }

    public void Dispose()
    {
        _http.Dispose();
        _fabrica.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var archivo in Directory.GetFiles(Path.GetDirectoryName(_base)!, Path.GetFileName(_base) + "*"))
        {
            try
            {
                File.Delete(archivo);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private async Task<long> CrearFacturaAsync(string referencia)
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{_empresa}/documentos/crear", new
        {
            concepto = "FAC",
            serie = "A",
            clienteCodigo = "PRUEBACS12",
            fecha = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            formaPago = "03",
            usoCfdi = "G03",
            regimenFiscal = "601",
            referencia,
            movimientos = new[] { new { productoCodigo = "PRUEBAPR1", unidades = 2, precio = 100, ivaPorcentaje = 16 } },
        });
        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        return (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private async Task TimbrarEnElWorkerAsync(long id)
    {
        var consulta = await ResultadoAsync(await _http.GetAsync($"/api/documentos/{id}/consultar"), HttpStatusCode.OK);
        var factura = await _documentos.BuscarAsync("FAC", "A", consulta.GetProperty("folio").GetInt64(), default);
        var emision = await _documentos.EmitirAsync(factura!, "clave", default);
        Assert.Equal(TipoResultadoDocumento.Hecho, emision.Tipo);
    }

    private static async Task<JsonElement> ResultadoAsync(HttpResponseMessage respuesta, HttpStatusCode esperado)
    {
        var texto = await respuesta.Content.ReadAsStringAsync();
        Assert.True(esperado == respuesta.StatusCode, $"{(int)respuesta.StatusCode}: {texto}");
        return JsonDocument.Parse(texto).RootElement.GetProperty("resultado");
    }

    private static async Task<ErrorApi> ErrorAsync(HttpResponseMessage respuesta)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        return (await respuesta.Content.ReadFromJsonAsync<ErrorApi>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;
    }

    private static decimal Total(JsonElement resultado) =>
        resultado.GetProperty("documento").GetProperty("total").GetDecimal();

    [Fact]
    public async Task Flujo_crear_agregar_actualizar_y_eliminar_movimiento_actualizar_y_eliminar_factura()
    {
        var id = await CrearFacturaAsync("FLUJO-1");

        var consulta = await ResultadoAsync(await _http.GetAsync($"/api/documentos/{id}/movimientos/consultar"), HttpStatusCode.OK);
        var original = consulta.GetProperty("movimientos")[0];
        Assert.Equal(232m, Total(consulta));
        Assert.Equal("PRUEBAPR1", original.GetProperty("productoCodigo").GetString());
        Assert.True(original.GetProperty("productoId").GetInt64() > 0);
        var idOriginal = original.GetProperty("movimientoId").GetInt32();

        var agregado = await ResultadoAsync(
            await _http.PostAsJsonAsync($"/api/documentos/{id}/movimientos/agregar", new { productoCodigo = "PRUEBAPR2", unidades = 1, ivaPorcentaje = 16 }),
            HttpStatusCode.Created);
        Assert.Equal(50m, agregado.GetProperty("movimiento").GetProperty("precio").GetDecimal());
        Assert.Equal(290m, Total(agregado));
        var idAgregado = agregado.GetProperty("movimiento").GetProperty("movimientoId").GetInt32();

        var actualizado = await ResultadoAsync(
            await _http.PatchAsJsonAsync($"/api/documentos/{id}/movimientos/{idAgregado}/actualizar", new { unidades = 3, observaciones = "Tres meses" }),
            HttpStatusCode.OK);
        Assert.Equal(3m, actualizado.GetProperty("movimiento").GetProperty("unidades").GetDecimal());
        Assert.Equal("Tres meses", actualizado.GetProperty("movimiento").GetProperty("observaciones").GetString());
        Assert.Equal(406m, Total(actualizado));

        var sinOriginal = await ResultadoAsync(await _http.DeleteAsync($"/api/documentos/{id}/movimientos/{idOriginal}/eliminar"), HttpStatusCode.OK);
        Assert.Equal(174m, Total(sinOriginal));
        Assert.Equal(idOriginal, sinOriginal.GetProperty("movimientoEliminado").GetInt32());

        var facturaActualizada = await ResultadoAsync(
            await _http.PatchAsJsonAsync($"/api/documentos/{id}/actualizar", new { referencia = "flujo-2", formaPago = "99", metodoPago = "ppd", observaciones = "Entrega parcial" }),
            HttpStatusCode.OK);
        var documento = facturaActualizada.GetProperty("documento");
        Assert.Equal("FLUJO-2", documento.GetProperty("referencia").GetString());
        Assert.Equal("PPD", documento.GetProperty("metodoPago").GetString());
        Assert.Equal("99", documento.GetProperty("formaPago").GetString());
        Assert.Equal(174m, documento.GetProperty("total").GetDecimal());

        var eliminada = await ResultadoAsync(await _http.DeleteAsync($"/api/documentos/{id}/eliminar"), HttpStatusCode.OK);
        Assert.True(eliminada.GetProperty("eliminado").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/documentos/{id}/consultar")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/api/documentos/{id}/movimientos/consultar")).StatusCode);
    }

    [Fact]
    public async Task Una_factura_timbrada_no_se_modifica_ni_se_elimina()
    {
        var id = await CrearFacturaAsync("TIMBRADA-1");
        await TimbrarEnElWorkerAsync(id);
        var movimientoId = (await ResultadoAsync(await _http.GetAsync($"/api/documentos/{id}/movimientos/consultar"), HttpStatusCode.OK))
            .GetProperty("movimientos")[0].GetProperty("movimientoId").GetInt32();

        var agregar = await ErrorAsync(await _http.PostAsJsonAsync($"/api/documentos/{id}/movimientos/agregar", new { productoCodigo = "PRUEBAPR2", unidades = 1, precio = 50 }));
        var actualizarMovimiento = await ErrorAsync(await _http.PatchAsJsonAsync($"/api/documentos/{id}/movimientos/{movimientoId}/actualizar", new { unidades = 5 }));
        var eliminarMovimiento = await ErrorAsync(await _http.DeleteAsync($"/api/documentos/{id}/movimientos/{movimientoId}/eliminar"));
        var actualizarFactura = await ErrorAsync(await _http.PatchAsJsonAsync($"/api/documentos/{id}/actualizar", new { referencia = "OTRA" }));
        var eliminarFactura = await ErrorAsync(await _http.DeleteAsync($"/api/documentos/{id}/eliminar"));

        const string NoSeModifica = "La factura ya está timbrada; no se puede modificar.";
        Assert.Equal(NoSeModifica, agregar.Mensaje);
        Assert.Equal(NoSeModifica, actualizarMovimiento.Mensaje);
        Assert.Equal(NoSeModifica, eliminarMovimiento.Mensaje);
        Assert.Equal(NoSeModifica, actualizarFactura.Mensaje);
        Assert.Equal("La factura ya está timbrada; no se puede eliminar; cancélela.", eliminarFactura.Mensaje);
        Assert.Equal(CodigosError.OperacionFallida, eliminarFactura.Codigo);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"/api/documentos/{id}/consultar")).StatusCode);
        Assert.Single((await ResultadoAsync(await _http.GetAsync($"/api/documentos/{id}/movimientos/consultar"), HttpStatusCode.OK)).GetProperty("movimientos").EnumerateArray());
    }

    [Theory]
    [InlineData("""{"productoCodigo":"PRUEBAPR2","unidades":1,"ivaPorcentaje":120}""", "Movimiento: ivaPorcentaje debe estar entre 0 y 100")]
    [InlineData("""{"productoCodigo":"PRUEBAPR2","unidades":1,"retencionIvaPorcentaje":-4}""", "Movimiento: retencionIvaPorcentaje debe estar entre 0 y 100")]
    [InlineData("""{"productoCodigo":"PRUEBAPR2","unidades":0}""", "Movimiento: unidades debe ser mayor que 0")]
    [InlineData("""{"productoCodigo":"PRUEBAPR2","unidades":1,"precio":-1}""", "Movimiento: precio debe ser 0 o mayor")]
    [InlineData("""{"unidades":1}""", "Movimiento: producto: indique productoId o productoCodigo")]
    [InlineData("""{"productoId":999999,"unidades":1}""", "Movimiento: producto: no existe el producto 999999 en la empresa EMPRESA1")]
    public async Task Agregar_movimiento_valida_como_al_crear_la_factura_y_no_manda_la_orden(string cuerpo, string detalle)
    {
        var id = await CrearFacturaAsync("VALIDA-1");

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/movimientos/agregar", new StringContent(cuerpo, System.Text.Encoding.UTF8, "application/json"));

        var error = await ErrorAsync(respuesta);
        Assert.Equal(CodigosError.Validacion, error.Codigo);
        Assert.Contains(detalle, error.Detalles);
        Assert.DoesNotContain(Operaciones.MovimientoAgregar, _worker.Tipos);
    }

    [Fact]
    public async Task Agregar_movimiento_por_productoId_usa_el_precio_actual_del_producto()
    {
        var id = await CrearFacturaAsync("PRECIO-1");
        var productoId = (await ResultadoAsync(await _http.GetAsync($"/api/documentos/{id}/movimientos/consultar"), HttpStatusCode.OK))
            .GetProperty("movimientos")[0].GetProperty("productoId").GetInt64();

        var agregado = await ResultadoAsync(
            await _http.PostAsJsonAsync($"/api/documentos/{id}/movimientos/agregar", new { productoId, unidades = 1 }),
            HttpStatusCode.Created);

        Assert.Equal(100m, agregado.GetProperty("movimiento").GetProperty("precio").GetDecimal());
        Assert.Equal("PRUEBAPR1", agregado.GetProperty("movimiento").GetProperty("productoCodigo").GetString());
        Assert.Contains(Operaciones.ProductoLeer, _worker.Tipos);
    }

    [Theory]
    [InlineData("""{"productoCodigo":"PRUEBAPR2"}""", "Para cambiar el producto, elimine el movimiento y agregue otro")]
    [InlineData("""{"productoId":1,"unidades":2}""", "Para cambiar el producto, elimine el movimiento y agregue otro")]
    [InlineData("""{}""", "No hay datos que actualizar: indique unidades, precio, ivaPorcentaje, retencionIvaPorcentaje, iepsPorcentaje u observaciones")]
    [InlineData("""{"observaciones":"   "}""", "No hay datos que actualizar: indique unidades, precio, ivaPorcentaje, retencionIvaPorcentaje, iepsPorcentaje u observaciones")]
    [InlineData("""{"iepsPorcentaje":101}""", "Movimiento: iepsPorcentaje debe estar entre 0 y 100")]
    [InlineData("""{"unidades":"muchas"}""", "Movimiento: unidades debe ser un número")]
    [InlineData("""{"unidades":-2}""", "Movimiento: unidades debe ser mayor que 0")]
    public async Task Actualizar_movimiento_valida_antes_de_mandar_la_orden(string cuerpo, string detalle)
    {
        var id = await CrearFacturaAsync("VALIDA-2");

        var respuesta = await _http.PatchAsync($"/api/documentos/{id}/movimientos/5/actualizar", new StringContent(cuerpo, System.Text.Encoding.UTF8, "application/json"));

        var error = await ErrorAsync(respuesta);
        Assert.Contains(detalle, error.Detalles);
        Assert.DoesNotContain(Operaciones.MovimientoActualizar, _worker.Tipos);
    }

    [Fact]
    public async Task Movimiento_con_id_cero_o_negativo_se_rechaza()
    {
        var id = await CrearFacturaAsync("VALIDA-3");

        var eliminar = await ErrorAsync(await _http.DeleteAsync($"/api/documentos/{id}/movimientos/0/eliminar"));
        var actualizar = await ErrorAsync(await _http.PatchAsJsonAsync($"/api/documentos/{id}/movimientos/-3/actualizar", new { unidades = 1 }));

        Assert.Contains("movimientoId debe ser un número entero mayor que 0", eliminar.Detalles);
        Assert.Contains("movimientoId debe ser un número entero mayor que 0", actualizar.Detalles);
        Assert.DoesNotContain(Operaciones.MovimientoEliminar, _worker.Tipos);
    }

    [Fact]
    public async Task Movimiento_de_otra_factura_no_se_toca()
    {
        var id = await CrearFacturaAsync("PROPIA-1");
        var otra = await CrearFacturaAsync("AJENA-1");
        var movimientoAjeno = (await ResultadoAsync(await _http.GetAsync($"/api/documentos/{otra}/movimientos/consultar"), HttpStatusCode.OK))
            .GetProperty("movimientos")[0].GetProperty("movimientoId").GetInt32();

        var error = await ErrorAsync(await _http.DeleteAsync($"/api/documentos/{id}/movimientos/{movimientoAjeno}/eliminar"));

        Assert.EndsWith($"no tiene el movimiento {movimientoAjeno}.", error.Mensaje);
        Assert.Single((await ResultadoAsync(await _http.GetAsync($"/api/documentos/{otra}/movimientos/consultar"), HttpStatusCode.OK)).GetProperty("movimientos").EnumerateArray());
    }

    [Theory]
    [InlineData("""{}""", "No hay datos que actualizar: indique referencia, fecha, formaPago, metodoPago u observaciones")]
    [InlineData("""{"referencia":"REFERENCIA DEMASIADO LARGA"}""", "Referencia admite hasta 20 caracteres")]
    [InlineData("""{"fecha":"02/12/2026"}""", "Fecha debe tener el formato aaaa-mm-dd")]
    [InlineData("""{"formaPago":"77"}""", "Forma de pago no es una clave del SAT")]
    [InlineData("""{"metodoPago":"XYZ"}""", "metodoPago debe ser PUE o PPD")]
    [InlineData("""{"metodoPago":"PPD","formaPago":"03"}""", "Con metodoPago PPD la forma de pago es 99 (por definir)")]
    [InlineData("""{"metodoPago":"PPD"}""", "Con metodoPago PPD la forma de pago es 99 (por definir)")]
    public async Task Actualizar_factura_valida_las_claves_del_sat_como_al_crear(string cuerpo, string detalle)
    {
        var id = await CrearFacturaAsync("VALIDA-4");

        var respuesta = await _http.PatchAsync($"/api/documentos/{id}/actualizar", new StringContent(cuerpo, System.Text.Encoding.UTF8, "application/json"));

        var error = await ErrorAsync(respuesta);
        Assert.Contains(detalle, error.Detalles);
        Assert.DoesNotContain(Operaciones.DocumentoActualizar, _worker.Tipos);
    }

    [Fact]
    public async Task Actualizar_solo_la_forma_de_pago_revisa_el_metodo_que_ya_tiene_la_factura()
    {
        var id = await CrearFacturaAsync("PAGO-1");
        await ResultadoAsync(await _http.PatchAsJsonAsync($"/api/documentos/{id}/actualizar", new { formaPago = "99", metodoPago = "PPD" }), HttpStatusCode.OK);

        var error = await ErrorAsync(await _http.PatchAsJsonAsync($"/api/documentos/{id}/actualizar", new { formaPago = "03" }));
        var correcto = await ResultadoAsync(await _http.PatchAsJsonAsync($"/api/documentos/{id}/actualizar", new { formaPago = "03", metodoPago = "PUE" }), HttpStatusCode.OK);

        Assert.Contains("Con metodoPago PPD la forma de pago es 99 (por definir)", error.Detalles);
        Assert.Equal("PUE", correcto.GetProperty("documento").GetProperty("metodoPago").GetString());
    }

    [Fact]
    public async Task Un_worker_anterior_responde_422_claro_en_cada_operacion()
    {
        var id = await CrearFacturaAsync("ANTERIOR-1");
        foreach (var operacion in new[] { Operaciones.MovimientosLeer, Operaciones.MovimientoAgregar, Operaciones.MovimientoActualizar, Operaciones.MovimientoEliminar, Operaciones.DocumentoActualizar, Operaciones.DocumentoEliminar })
        {
            _worker.OperacionesNoImplementadas.Add(operacion);
        }

        var respuestas = new[]
        {
            await _http.GetAsync($"/api/documentos/{id}/movimientos/consultar"),
            await _http.PostAsJsonAsync($"/api/documentos/{id}/movimientos/agregar", new { productoCodigo = "PRUEBAPR2", unidades = 1, precio = 50 }),
            await _http.PatchAsJsonAsync($"/api/documentos/{id}/movimientos/1/actualizar", new { unidades = 2 }),
            await _http.DeleteAsync($"/api/documentos/{id}/movimientos/1/eliminar"),
            await _http.PatchAsJsonAsync($"/api/documentos/{id}/actualizar", new { referencia = "NUEVA" }),
            await _http.DeleteAsync($"/api/documentos/{id}/eliminar"),
        };

        foreach (var respuesta in respuestas)
        {
            var error = await ErrorAsync(respuesta);
            Assert.Equal(CodigosError.OperacionFallida, error.Codigo);
            Assert.StartsWith("El worker de esta empresa es de una versión anterior", error.Mensaje);
        }

        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"/api/documentos/{id}/consultar")).StatusCode);
    }

    [Theory]
    [InlineData("1234567")]
    [InlineData("123456789")]
    [InlineData("8111220A")]
    [InlineData("ABCDEFGH")]
    public async Task Crear_o_actualizar_producto_con_clave_sat_sin_8_digitos_responde_422(string claveSat)
    {
        var creacion = await _http.PostAsJsonAsync($"/api/empresas/{_empresa}/productos/crear", new { codigo = "SERV0001", nombre = "Servicio", unidadBase = "PIEZA", precio1 = 10, claveSat });
        var productoId = await ProductoValidoAsync();
        var actualizacion = await _http.PatchAsJsonAsync($"/api/productos/{productoId}/actualizar", new { claveSat });

        Assert.Contains("Clave SAT debe tener 8 dígitos", (await ErrorAsync(creacion)).Detalles);
        Assert.Contains("Clave SAT debe tener 8 dígitos", (await ErrorAsync(actualizacion)).Detalles);
        Assert.DoesNotContain(Operaciones.ProductoActualizar, _worker.Tipos);
    }

    [Fact]
    public async Task Crear_o_actualizar_producto_con_clave_sat_que_no_esta_en_el_catalogo_responde_422()
    {
        var creacion = await _http.PostAsJsonAsync($"/api/empresas/{_empresa}/productos/crear", new { codigo = "SERV0003", nombre = "Servicio", unidadBase = "PIEZA", precio1 = 10, claveSat = "99999999" });
        var productoId = await ProductoValidoAsync();
        var actualizacion = await _http.PatchAsJsonAsync($"/api/productos/{productoId}/actualizar", new { claveSat = "99999999" });

        Assert.Contains("La clave SAT 99999999 no existe o no está vigente en el catálogo c_ClaveProdServ del SAT", (await ErrorAsync(creacion)).Detalles);
        Assert.Contains("La clave SAT 99999999 no existe o no está vigente en el catálogo c_ClaveProdServ del SAT", (await ErrorAsync(actualizacion)).Detalles);
        Assert.DoesNotContain(Operaciones.ProductoActualizar, _worker.Tipos);
    }

    private async Task<long> ProductoValidoAsync()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{_empresa}/productos/crear", new { codigo = "SERV0002", nombre = "Servicio", unidadBase = "PIEZA", precio1 = 10, claveSat = "81112200" });
        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        return (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    [Fact]
    public async Task Producto_con_clave_sat_de_8_digitos_se_crea_y_se_actualiza()
    {
        var productoId = await ProductoValidoAsync();

        var actualizado = await ResultadoAsync(await _http.PatchAsJsonAsync($"/api/productos/{productoId}/actualizar", new { claveSat = " 84111506 " }), HttpStatusCode.OK);

        Assert.Equal("84111506", actualizado.GetProperty("claveSat").GetString());
    }

    [Fact]
    public void Las_rutas_de_documentos_estan_en_la_documentacion_de_la_api()
    {
        var yaml = File.ReadAllText(Path.Combine(CarpetaDeLaDocumentacion(), "openapi.yaml")).Replace("\r\n", "\n");
        var documentadas = Regex.Matches(yaml, @"^  (/api/[^:]+):\n((?:    .*\n)*)", RegexOptions.Multiline)
            .SelectMany(ruta => Regex.Matches(ruta.Groups[2].Value, @"^    (get|post|patch|delete):", RegexOptions.Multiline)
                .Select(metodo => $"{metodo.Groups[1].Value.ToUpperInvariant()} {ruta.Groups[1].Value}"))
            .ToHashSet();
        var mapeadas = _fabrica.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(ruta => ruta.RoutePattern.RawText is { } patron && patron.StartsWith("/api/documentos/{id:long}/", StringComparison.Ordinal))
            .SelectMany(ruta => (ruta.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(metodo => $"{metodo} {Regex.Replace(ruta.RoutePattern.RawText!, ":(long|int)", string.Empty)}"))
            .ToList();

        Assert.Contains("DELETE /api/documentos/{id}/eliminar", mapeadas);
        Assert.Contains("PATCH /api/documentos/{id}/movimientos/{movimientoId}/actualizar", mapeadas);
        Assert.All(mapeadas, ruta => Assert.Contains(ruta, documentadas));
    }

    private static string CarpetaDeLaDocumentacion()
    {
        var directorio = new DirectoryInfo(AppContext.BaseDirectory);
        while (directorio is not null && !File.Exists(Path.Combine(directorio.FullName, "Acusa.Sdk.slnx")))
        {
            directorio = directorio.Parent;
        }

        return Path.Combine(directorio!.FullName, "src", "Acusa.Orquestador", "wwwroot", "api-docs");
    }
}
