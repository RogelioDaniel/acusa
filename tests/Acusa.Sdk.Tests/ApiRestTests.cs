using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acusa.Contrato;
using Acusa.Orquestador;
using Acusa.Orquestador.Facturacion;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Acusa.Sdk.Tests;

public sealed class ApiRestTests : IDisposable
{
    private sealed record Orden(string Empresa, string Tipo, JsonElement Payload, bool Encolada, string? Llave = null);

    private sealed class WorkerSimulado : IEjecutorOrdenes
    {
        private readonly object _candado = new();
        private int _tareas;

        public List<Orden> Ordenes { get; } = [];

        public List<JsonObject> ListaDirecciones { get; } = [];

        public Dictionary<(string Cliente, int Tipo), JsonObject> Direcciones =>
            ListaDirecciones
                .GroupBy(direccion => (direccion["codigoCliente"]!.GetValue<string>(), direccion["tipo"]!.GetValue<int>()))
                .ToDictionary(grupo => grupo.Key, grupo => grupo.First());

        public bool SinVariasDirecciones { get; set; }

        public HashSet<string> OperacionesNoImplementadas { get; } = [];

        private int _ultimaDireccion;

        public HashSet<string> TiposSinRespuesta { get; } = [];

        public string? UuidAlTimbrar { get; set; } = "AAAAAAAA-0000-4000-8000-000000000001";

        public string? UuidDelDocumento { get; set; }

        public Task<ResultadoOrden> EncolarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct)
        {
            lock (_candado)
            {
                Ordenes.Add(new Orden(empresa, tipo, JsonSerializer.SerializeToElement(payload), true));
                _tareas++;
                return Task.FromResult(new ResultadoOrden(false, null, null, null, true, $"tarea{_tareas}"));
            }
        }

        public Task<ResultadoOrden> EjecutarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct)
        {
            lock (_candado)
            {
                var datos = JsonSerializer.SerializeToElement(payload);
                Ordenes.Add(new Orden(empresa, tipo, datos, false, llave));
                if (llave is not null && _ordenesPorLlave.TryGetValue(llave, out var anterior))
                {
                    if (anterior.Datos != datos.GetRawText())
                    {
                        return Task.FromResult(new ResultadoOrden(false, null, EjecutorCola.MensajeOrdenCambiada, null, false, anterior.Resultado.TareaId));
                    }

                    return Task.FromResult(anterior.Resultado with { Repetida = true });
                }

                _tareas++;
                var tareaId = $"tarea{_tareas}";
                var resultado = Responder(tipo, datos, tareaId);
                if (llave is not null)
                {
                    _ordenesPorLlave[llave] = (datos.GetRawText(), resultado);
                }

                return Task.FromResult(resultado);
            }
        }

        private readonly Dictionary<string, (string Datos, ResultadoOrden Resultado)> _ordenesPorLlave = [];

        private ResultadoOrden Responder(string tipo, JsonElement datos, string tareaId)
        {
            if (TiposSinRespuesta.Contains(tipo))
            {
                return new ResultadoOrden(false, null, "El worker no respondió a tiempo; la tarea sigue en la cola.", null, true, tareaId);
            }

            if (tipo == Operaciones.DireccionLeer)
            {
                var clave = (datos.GetProperty("codigoCliente").GetString()!, datos.GetProperty("tipo").GetInt32());
                if (Direcciones.TryGetValue(clave, out var direccion))
                {
                    return Correcto(JsonSerializer.SerializeToElement(direccion), tareaId);
                }

                return new ResultadoOrden(false, null, $"El cliente {clave.Item1} no tiene dirección de tipo {clave.Item2}.", null, false, tareaId);
            }

            if (tipo == Operaciones.DireccionCrear)
            {
                var direccion = JsonNode.Parse(datos.GetRawText())!.AsObject();
                var clave = (direccion["codigoCliente"]!.GetValue<string>(), direccion["tipo"]!.GetValue<int>());
                if (Direcciones.TryGetValue(clave, out var existente))
                {
                    direccion["idDireccion"] = existente["idDireccion"]!.GetValue<int>();
                    ListaDirecciones[ListaDirecciones.IndexOf(existente)] = direccion;
                    return Correcto(JsonSerializer.SerializeToElement(direccion), tareaId);
                }

                return Correcto(JsonSerializer.SerializeToElement(AgregarDireccion(direccion)), tareaId);
            }

            if (tipo is Operaciones.DireccionesLeer or Operaciones.DireccionAgregar or Operaciones.DireccionActualizar && SinVariasDirecciones)
            {
                return new ResultadoOrden(false, null, $"Este worker no implementa '{tipo}'.", null, false, tareaId);
            }

            if (tipo == Operaciones.DireccionesLeer)
            {
                var codigoCliente = datos.GetProperty("codigoCliente").GetString();
                var delCliente = ListaDirecciones.Where(direccion => direccion["codigoCliente"]!.GetValue<string>() == codigoCliente).ToList();
                return Correcto(JsonSerializer.SerializeToElement(delCliente), tareaId);
            }

            if (tipo == Operaciones.DireccionAgregar)
            {
                return Correcto(JsonSerializer.SerializeToElement(AgregarDireccion(JsonNode.Parse(datos.GetRawText())!.AsObject())), tareaId);
            }

            if (tipo == Operaciones.DireccionActualizar)
            {
                var cambios = JsonNode.Parse(datos.GetRawText())!.AsObject();
                var idDireccion = cambios["idDireccion"]!.GetValue<int>();
                var existente = ListaDirecciones.FirstOrDefault(direccion => direccion["idDireccion"]!.GetValue<int>() == idDireccion);
                if (existente is null)
                {
                    return new ResultadoOrden(false, null, $"La dirección {idDireccion} no es del cliente.", null, false, tareaId);
                }

                ListaDirecciones[ListaDirecciones.IndexOf(existente)] = cambios;
                return Correcto(JsonSerializer.SerializeToElement(cambios), tareaId);
            }

            if (tipo == Operaciones.ClienteCrear && datos.GetProperty("codigo").GetString() == "EXISTE")
            {
                return new ResultadoOrden(false, null, "Ya existe el cliente EXISTE.", null, false, tareaId);
            }

            if (tipo is Operaciones.ClientesLeer or Operaciones.ProductosLeer)
            {
                return Correcto(PaginaDelCatalogo(datos), tareaId);
            }

            if (tipo == Operaciones.ProductoLeer)
            {
                return Correcto(JsonSerializer.SerializeToElement(new { codigo = datos.GetProperty("codigo").GetString(), precio1 = 25 }), tareaId);
            }

            if (OperacionesNoImplementadas.Contains(tipo))
            {
                return new ResultadoOrden(false, null, $"Este worker no implementa '{tipo}'.", null, false, tareaId);
            }

            if (tipo == Operaciones.AbonoCrear)
            {
                return Correcto(JsonSerializer.SerializeToElement(new { id = 41, concepto = datos.GetProperty("concepto").GetString(), serie = "P", folio = 3 }), tareaId);
            }

            if (tipo is Operaciones.DocumentoCrear or Operaciones.DocumentoCrearConOpciones)
            {
                return Correcto(JsonSerializer.SerializeToElement(new { id = 40, concepto = datos.GetProperty("concepto").GetString(), serie = "A", folio = 7 }), tareaId);
            }

            if (tipo == Operaciones.DocumentoEmitir)
            {
                return Correcto(JsonSerializer.SerializeToElement(new { uuid = UuidAlTimbrar }), tareaId);
            }

            if (tipo == Operaciones.DocumentoLeer)
            {
                return Correcto(JsonSerializer.SerializeToElement(new { id = 40, concepto = datos.GetProperty("concepto").GetString(), serie = "A", folio = 7, uuid = UuidDelDocumento }), tareaId);
            }

            if (tipo == Operaciones.DocumentoObtenerArchivo)
            {
                return Correcto(JsonSerializer.SerializeToElement(new { archivos = new[] { new { tipo = "xml", base64 = "PHhtbC8+" } } }), tareaId);
            }

            return Correcto(datos, tareaId);
        }

        private static ResultadoOrden Correcto(JsonElement datos, string tareaId) => new(true, datos, null, null, false, tareaId);

        private static readonly string[] CodigosDelCatalogo = ["CLI1", "CLI2", "CLI3"];

        private static JsonElement PaginaDelCatalogo(JsonElement datos)
        {
            var pagina = datos.GetProperty("pagina").GetInt32();
            var porPagina = datos.GetProperty("porPagina").GetInt32();
            var elementos = CodigosDelCatalogo
                .Skip((pagina - 1) * porPagina)
                .Take(porPagina)
                .Select(codigo => new { codigo, razonSocial = $"Cliente {codigo}", tipo = 1, email = $"{codigo}@ejemplo.com" });
            return JsonSerializer.SerializeToElement(new { pagina, porPagina, total = CodigosDelCatalogo.Length, elementos });
        }

        private JsonObject AgregarDireccion(JsonObject direccion)
        {
            _ultimaDireccion++;
            direccion["idDireccion"] = _ultimaDireccion + 100;
            ListaDirecciones.Add(direccion);
            return direccion;
        }
    }

    private readonly string _base = Path.Combine(Path.GetTempPath(), $"acusa-rest-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Acusa.Orquestador.Seguridad> _fabrica;
    private readonly WorkerSimulado _worker = new();
    private readonly HttpClient _http;
    private readonly Almacen _almacen;
    private readonly string _clienteId;
    private readonly Dictionary<string, long> _empresas;

    private long Empresa1 => _empresas["EMPRESA1"];

    public ApiRestTests()
    {
        _fabrica = new WebApplicationFactory<Acusa.Orquestador.Seguridad>().WithWebHostBuilder(constructor =>
        {
            constructor.UseSetting("Orquestador:BaseDatos", _base);
            constructor.UseSetting("Orquestador:SecretoJwt", "secreto-de-prueba-con-mas-de-32-caracteres!!");
            constructor.UseSetting("Orquestador:ClaveAdmin", "clave-admin-de-prueba-16+");
            constructor.ConfigureTestServices(servicios => servicios.AddSingleton<IEjecutorOrdenes>(_worker));
        });
        _http = _fabrica.CreateClient();
        _almacen = _fabrica.Services.GetRequiredService<Almacen>();
        _clienteId = _almacen.CrearCliente("Cliente de prueba");
        _almacen.AgregarEmpresa(_clienteId, "EMPRESA1");
        _almacen.AgregarEmpresa(_clienteId, "EMPRESA2");
        _empresas = _almacen.EmpresasConId(_clienteId).ToDictionary(empresa => empresa.Nombre, empresa => empresa.Id);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _almacen.CrearLlave(_clienteId, Roles.Api, "prueba"));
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
        }
    }

    private static object ClienteNuevo(string codigo = "CLI1") => new
    {
        codigo,
        razonSocial = "Cliente Ejemplo SA de CV",
        rfc = "XAXX010101000",
        codigoPostal = "06600",
        pais = "México",
        email = "facturacion@ejemplo.com",
    };

    private async Task<long> CrearClienteAsync(string codigo = "CLI1", string empresa = "EMPRESA1")
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{_empresas[empresa]}/clientes/crear", ClienteNuevo(codigo));
        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        return (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private async Task<long> CrearDocumentoAsync()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10 } },
        });
        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        return (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();
    }

    private static async Task<ErrorApi> LeerErrorAsync(HttpResponseMessage respuesta) =>
        (await respuesta.Content.ReadFromJsonAsync<ErrorApi>(new JsonSerializerOptions(JsonSerializerDefaults.Web)))!;

    [Fact]
    public async Task TimbrarVarios_ConMaximoPorLoteDelCliente_RechazaLoQueLoExcede()
    {
        _almacen.GuardarAjusteEntero(_clienteId, Almacen.AjusteMaximoPorLote, 2);

        var respuesta = await _http.PostAsJsonAsync("/api/documentos/timbrar", new { documentos = new[] { 1, 2, 3 } });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("entre 1 y 2"));
    }

    [Fact]
    public async Task TimbrarVarios_SinAjusteDelCliente_UsaElMaximoPorOmision()
    {
        var respuesta = await _http.PostAsJsonAsync("/api/documentos/timbrar", new { documentos = Array.Empty<int>() });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("entre 1 y 500"));
    }

    [Fact]
    public async Task Error_SoloTraeDetalles_SinCampoMensaje()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/clientes/crear", new { codigo = "EXISTE", razonSocial = "X", rfc = "XAXX010101000", codigoPostal = "06600", pais = "México" });

        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
        Assert.False(cuerpo.TryGetProperty("mensaje", out _));
        Assert.Contains("Ya existe", cuerpo.GetProperty("detalles")[0].GetString());
    }

    [Fact]
    public async Task CrearCliente_ConLimiteDeCredito_MandaCeroAlWorker()
    {
        await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/clientes/crear", new { codigo = "CLI8", razonSocial = "X", rfc = "XAXX010101000", codigoPostal = "06600", pais = "México", limiteCredito = 5000 });

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClienteCrear);
        Assert.Equal(0, creacion.Payload.GetProperty("limiteCredito").GetInt32());
    }

    [Fact]
    public async Task CrearDocumento_MovimientoSinPrecio_UsaElPrecioDelProducto()
    {
        await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1 } },
        });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
        Assert.Equal(25m, creacion.Payload.GetProperty("partidas")[0].GetProperty("precio").GetDecimal());
    }

    [Fact]
    public async Task CrearDocumento_MovimientoConObservaciones_LasEnviaAlWorker()
    {
        await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10, observaciones = " Campaña de diciembre " } },
        });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
        Assert.Equal("Campaña de diciembre", creacion.Payload.GetProperty("partidas")[0].GetProperty("observaciones").GetString());
    }

    [Fact]
    public async Task CrearDocumento_ObservacionesMasLargasQueElLimite_Responde422()
    {
        await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10, observaciones = new string('A', 901) } },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains("Movimiento 1: observaciones admite hasta 900 caracteres", await respuesta.Content.ReadAsStringAsync());
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
    }

    [Fact]
    public async Task ListarEmpresas_DevuelveElIdDeCadaEmpresa()
    {
        var empresas = await _http.GetFromJsonAsync<JsonElement>("/api/empresas/listar");

        var primera = empresas.EnumerateArray().Single(empresa => empresa.GetProperty("nombre").GetString() == "EMPRESA1");
        Assert.Equal(Empresa1, primera.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task CrearCliente_ConElNombreDeLaEmpresaEnLaRuta_Responde404()
    {
        var respuesta = await _http.PostAsJsonAsync("/api/empresas/EMPRESA1/clientes/crear", ClienteNuevo());

        Assert.Equal(HttpStatusCode.NotFound, respuesta.StatusCode);
        Assert.Empty(_worker.Ordenes);
    }

    [Fact]
    public async Task CrearCliente_ConElIdDeLaEmpresa_MandaLaOrdenAEsaEmpresa()
    {
        await CrearClienteAsync("CLI7", "EMPRESA2");

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClienteCrear);
        Assert.Equal("EMPRESA2", creacion.Empresa);
    }

    [Fact]
    public async Task CrearCliente_SinPais_Responde422()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/clientes/crear", new { codigo = "CLI1", razonSocial = "X", rfc = "XAXX010101000", codigoPostal = "06600" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains("El campo País no puede estar vacío", (await LeerErrorAsync(respuesta)).Detalles);
    }

    [Fact]
    public async Task CrearCliente_CuerpoConUtf8Invalido_Responde400()
    {
        var bytes = Encoding.Latin1.GetBytes("{\"codigo\":\"CLI1\",\"razonSocial\":\"X\",\"rfc\":\"XAXX010101000\",\"codigoPostal\":\"06600\",\"pais\":\"México\"}");
        using var contenido = new ByteArrayContent(bytes);
        contenido.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var respuesta = await _http.PostAsync($"/api/empresas/{Empresa1}/clientes/crear", contenido);

        Assert.Equal(HttpStatusCode.BadRequest, respuesta.StatusCode);
        Assert.Empty(_worker.Ordenes);
    }

    [Fact]
    public async Task CrearCliente_CuerpoQueNoEsObjeto_Responde400()
    {
        using var contenido = new StringContent("[1,2]", Encoding.UTF8, "application/json");

        var respuesta = await _http.PostAsync($"/api/empresas/{Empresa1}/clientes/crear", contenido);

        Assert.Equal(HttpStatusCode.BadRequest, respuesta.StatusCode);
    }

    [Fact]
    public async Task CrearCliente_ConRegimenYUso_LosGuardaConUnaActualizacion()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/clientes/crear", new { codigo = "CLI1", razonSocial = "X", rfc = "XAXX010101000", codigoPostal = "06600", pais = "México", regimenFiscal = "601", usoCfdi = "G03" });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var actualizacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClienteActualizar);
        Assert.Equal("601", actualizacion.Payload.GetProperty("regimenFiscal").GetString());
        Assert.Equal("G03", actualizacion.Payload.GetProperty("usoCfdi").GetString());
        Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DireccionCrear);
    }

    [Fact]
    public async Task CrearCliente_SinRespuestaATiempo_Responde202SinCrearLaDireccion()
    {
        _worker.TiposSinRespuesta.Add(Operaciones.ClienteCrear);

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/clientes/crear", ClienteNuevo());

        Assert.Equal(HttpStatusCode.Accepted, respuesta.StatusCode);
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.DireccionCrear);
        Assert.Contains("direcciones/crear", (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("mensaje").GetString());
    }

    [Fact]
    public async Task CrearDocumento_ActualizacionDelClienteSinRespuesta_EncolaLaFactura()
    {
        await CrearClienteAsync();
        _worker.TiposSinRespuesta.Add(Operaciones.ClienteActualizar);

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10 } },
        });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
    }

    [Fact]
    public async Task CrearCliente_ConCorreo_NoEnviaElCorreoAlWorker()
    {
        await CrearClienteAsync();

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClienteCrear);
        Assert.False(creacion.Payload.TryGetProperty("email", out _));
    }

    [Fact]
    public async Task CrearCliente_DatosCompletos_GuardaLaDireccionFiscalConTipoCeroYPais()
    {
        var id = await CrearClienteAsync();

        Assert.True(id > 0);
        var direccion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DireccionCrear).Payload;
        Assert.Equal(0, direccion.GetProperty("tipo").GetInt32());
        Assert.Equal("México", direccion.GetProperty("pais").GetString());
    }

    [Fact]
    public async Task LeerCliente_PorId_ConsultaElCodigoEnSuEmpresa()
    {
        var id = await CrearClienteAsync("CLI9", "EMPRESA2");

        var respuesta = await _http.GetAsync($"/api/clientes/{id}/consultar");

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var lectura = _worker.Ordenes[^1];
        Assert.Equal(Operaciones.ClienteLeer, lectura.Tipo);
        Assert.Equal("EMPRESA2", lectura.Empresa);
        Assert.Equal("CLI9", lectura.Payload.GetProperty("codigo").GetString());
    }

    [Fact]
    public async Task LeerCliente_IdDeOtroCliente_Responde404()
    {
        var otroCliente = _almacen.CrearCliente("Otro");
        _almacen.AgregarEmpresa(otroCliente, "EMPRESA1");
        var idAjeno = _almacen.RegistrarRecurso(otroCliente, "cliente", "EMPRESA1", "AJENO");

        var respuesta = await _http.GetAsync($"/api/clientes/{idAjeno}/consultar");

        Assert.Equal(HttpStatusCode.NotFound, respuesta.StatusCode);
    }

    [Fact]
    public async Task BuscarCliente_PorCodigo_DevuelveElMismoIdQueAlCrearlo()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/empresas/{Empresa1}/clientes/buscar?codigo=CLI1");

        Assert.Equal(id, respuesta.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task ListarClientes_SinParametros_PidePrimeraPaginaDeCien()
    {
        await _http.GetAsync($"/api/empresas/{Empresa1}/clientes/listar");

        var orden = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClientesLeer);
        Assert.Equal(1, orden.Payload.GetProperty("pagina").GetInt32());
        Assert.Equal(PaginasDeCatalogo.PorPaginaPorOmision, orden.Payload.GetProperty("porPagina").GetInt32());
    }

    [Fact]
    public async Task ListarClientes_ClienteYaCreado_TraeElMismoIdQueAlCrearlo()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/empresas/{Empresa1}/clientes/listar");

        var primero = respuesta.GetProperty("elementos")[0];
        Assert.Equal("CLI1", primero.GetProperty("codigo").GetString());
        Assert.Equal(id, primero.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task ListarClientes_ClienteNuevo_SuIdSirveParaConsultarlo()
    {
        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/empresas/{Empresa1}/clientes/listar");
        var id = respuesta.GetProperty("elementos")[2].GetProperty("id").GetInt64();

        await _http.GetAsync($"/api/clientes/{id}/consultar");

        var consulta = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClienteLeer);
        Assert.Equal("CLI3", consulta.Payload.GetProperty("codigo").GetString());
    }

    [Fact]
    public async Task ListarClientes_SegundaPaginaDeDos_TraeElTercerClienteYElTotal()
    {
        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/empresas/{Empresa1}/clientes/listar?pagina=2&porPagina=2");

        Assert.Equal(2, respuesta.GetProperty("pagina").GetInt32());
        Assert.Equal(3, respuesta.GetProperty("total").GetInt32());
        Assert.Equal(2, respuesta.GetProperty("totalPaginas").GetInt32());
        Assert.Equal("CLI3", Assert.Single(respuesta.GetProperty("elementos").EnumerateArray()).GetProperty("codigo").GetString());
    }

    [Fact]
    public async Task ListarClientes_ConCorreo_NoLoDevuelve()
    {
        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/empresas/{Empresa1}/clientes/listar");

        Assert.All(respuesta.GetProperty("elementos").EnumerateArray(), elemento => Assert.False(elemento.TryGetProperty("email", out _)));
    }

    [Fact]
    public async Task ListarProductos_PideLaOperacionDeProductos_ConIdsDeProducto()
    {
        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/empresas/{Empresa1}/productos/listar?porPagina=3");
        var id = respuesta.GetProperty("elementos")[0].GetProperty("id").GetInt64();

        var consulta = await _http.GetAsync($"/api/productos/{id}/consultar");

        Assert.Contains(_worker.Ordenes, orden => orden.Tipo == Operaciones.ProductosLeer);
        Assert.Equal(HttpStatusCode.OK, consulta.StatusCode);
    }

    [Theory]
    [InlineData("pagina=0")]
    [InlineData("porPagina=501")]
    [InlineData("porPagina=diez")]
    public async Task ListarProductos_PaginaFueraDeRango_Responde422SinMandarOrden(string consulta)
    {
        var respuesta = await _http.GetAsync($"/api/empresas/{Empresa1}/productos/listar?{consulta}");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.ProductosLeer);
    }

    [Fact]
    public async Task ListarClientes_WorkerSinRespuesta_Responde202ConLaTarea()
    {
        _worker.TiposSinRespuesta.Add(Operaciones.ClientesLeer);

        var respuesta = await _http.GetAsync($"/api/empresas/{Empresa1}/clientes/listar");

        Assert.Equal(HttpStatusCode.Accepted, respuesta.StatusCode);
    }

    [Fact]
    public async Task ActualizarCliente_ConCorreo_SoloEnviaLosDatosPermitidos()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PatchAsJsonAsync($"/api/clientes/{id}/actualizar", new { razonSocial = "Nuevo Nombre", email = "x@ejemplo.com" });

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var actualizacion = _worker.Ordenes[^1].Payload;
        Assert.Equal("Nuevo Nombre", actualizacion.GetProperty("razonSocial").GetString());
        Assert.False(actualizacion.TryGetProperty("email", out _));
    }

    [Fact]
    public async Task LeerDirecciones_SoloFiscal_DevuelveUnaLista()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/clientes/{id}/direcciones/consultar");

        var direcciones = respuesta.GetProperty("resultado");
        Assert.Equal(1, direcciones.GetArrayLength());
        Assert.Equal(0, direcciones[0].GetProperty("tipo").GetInt32());
    }

    [Fact]
    public async Task LeerDirecciones_FiltroDeTipoInvalido_Responde422()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.GetAsync($"/api/clientes/{id}/direcciones/consultar?tipo=5");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
    }

    [Fact]
    public async Task CrearDireccion_TipoQueYaExiste_Responde409()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{id}/direcciones/crear", new { tipo = 0, codigoPostal = "06600", pais = "México" });

        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
    }

    [Fact]
    public async Task CrearDireccion_EnvioNueva_Responde201()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{id}/direcciones/crear", new { tipo = 1, codigoPostal = "42501", pais = "México" });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        Assert.True(_worker.Direcciones.ContainsKey(("CLI1", 1)));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-1)]
    public async Task CrearDireccion_TipoFueraDelEnum_Responde422(int tipo)
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{id}/direcciones/crear", new { tipo, codigoPostal = "42501", pais = "México" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
    }

    [Fact]
    public async Task ActualizarDireccion_SoloCalle_ConservaLosDemasCampos()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PatchAsJsonAsync($"/api/clientes/{id}/direcciones/actualizar", new { calle = "Av. Reforma" });

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var guardada = _worker.Direcciones[("CLI1", 0)];
        Assert.Equal("Av. Reforma", guardada["calle"]!.GetValue<string>());
        Assert.Equal("06600", guardada["codigoPostal"]!.GetValue<string>());
        Assert.Equal("México", guardada["pais"]!.GetValue<string>());
    }

    [Fact]
    public async Task ActualizarDireccion_TipoQueNoExiste_Responde404()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PatchAsJsonAsync($"/api/clientes/{id}/direcciones/actualizar", new { tipo = 1, calle = "Calle Uno" });

        Assert.Equal(HttpStatusCode.NotFound, respuesta.StatusCode);
    }

    [Fact]
    public async Task CrearDocumento_Completado_DevuelveElIdDeAcusa()
    {
        var id = await CrearDocumentoAsync();

        var recurso = _almacen.BuscarRecurso(_clienteId, "documento", id);
        Assert.NotNull(recurso);
        Assert.Equal("5|A|7", recurso.Clave);
    }

    [Fact]
    public async Task CrearDocumento_ProductoPorIdDeOtraEmpresa_Responde422()
    {
        var idProducto = _almacen.RegistrarRecurso(_clienteId, "producto", "EMPRESA2", "PR2");

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoId = idProducto, unidades = 1, precio = 10 } },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
    }

    [Fact]
    public async Task Timbrar_PorId_EmiteElDocumentoYDevuelveElXml()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("<xml/>", cuerpo.GetProperty("xml").GetString());
        var emision = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoEmitir).Payload;
        Assert.Equal(7, emision.GetProperty("folio").GetInt64());
    }

    [Fact]
    public async Task Cancelar_SinMotivo_Responde422()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/documentos/{id}/cancelar", new { });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
    }

    [Fact]
    public async Task Cancelar_MotivoValido_EnviaLaCancelacion()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/documentos/{id}/cancelar", new { motivo = "02" });

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        Assert.Equal("02", _worker.Ordenes[^1].Payload.GetProperty("motivo").GetString());
    }

    [Fact]
    public async Task RutasAnteriores_TimbradoYCancelacion_YaNoExisten()
    {
        var timbrado = await _http.PostAsync("/api/empresas/EMPRESA1/documentos/5/A/7/timbrado", null);
        var cancelacion = await _http.PostAsJsonAsync("/api/empresas/EMPRESA1/documentos/cancelacion", new { documentos = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.NotFound, timbrado.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, cancelacion.StatusCode);
    }

    [Fact]
    public async Task TimbrarVarios_DocumentosValidos_Responde202SinEsperarYUnaTareaPorDocumento()
    {
        var id = await CrearDocumentoAsync();
        var otroId = _almacen.RegistrarRecurso(_clienteId, "documento", "EMPRESA1", "5|A|8");

        var respuesta = await _http.PostAsJsonAsync("/api/documentos/timbrar", new { documentos = new[] { id, otroId } });

        Assert.Equal(HttpStatusCode.Accepted, respuesta.StatusCode);
        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, cuerpo.GetProperty("tareas").GetArrayLength());
        Assert.Equal(2, _worker.Ordenes.Count(orden => orden.Encolada && orden.Tipo == Operaciones.DocumentoEmitir));
    }

    [Fact]
    public async Task TimbrarVarios_MasDelMaximoConfigurado_Responde422()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsJsonAsync("/api/documentos/timbrar", new { documentos = new[] { id, id, id, id } });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
    }

    [Fact]
    public async Task CancelarVarios_DocumentoInexistente_Responde422SinEncolar()
    {
        var respuesta = await _http.PostAsJsonAsync("/api/documentos/cancelar", new { documentos = new[] { new { id = 999, motivo = "02" } } });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Encolada);
    }

    [Fact]
    public async Task CancelarVarios_ConMotivo_EncolaCadaCancelacion()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsJsonAsync("/api/documentos/cancelar", new { documentos = new[] { new { id, motivo = "02" } } });

        Assert.Equal(HttpStatusCode.Accepted, respuesta.StatusCode);
        Assert.Single(_worker.Ordenes, orden => orden.Encolada && orden.Tipo == Operaciones.DocumentoCancelar);
    }

    [Fact]
    public async Task TareasPendientes_TareasEnCola_LasLista()
    {
        _almacen.EncolarTarea(_clienteId, "EMPRESA1", Operaciones.DocumentoEmitir, "{}");

        var tareas = await _http.GetFromJsonAsync<JsonElement>("/api/tareas/pendientes");

        Assert.Equal(1, tareas.GetArrayLength());
    }
    [Fact]
    public async Task TimbrarVarios_DocumentoRepetidoEnLaLista_Responde422SinEncolar()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsJsonAsync("/api/documentos/timbrar", new { documentos = new[] { id, id } });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Encolada);
    }

    [Fact]
    public async Task CrearCliente_CodigoQueYaExiste_Responde409()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/clientes/crear", ClienteNuevo("EXISTE"));

        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
        Assert.Equal(CodigosError.Conflicto, (await LeerErrorAsync(respuesta)).Codigo);
    }

    [Fact]
    public async Task CrearDocumento_ConReferenciaSinIdempotencyKey_UsaLaReferenciaComoLlave()
    {
        await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-11-25",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            referencia = "FAC-0001",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10 } },
        });

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
        Assert.Equal("referencia:EMPRESA1:FAC-0001:documento", creacion.Llave);
    }

    private static JsonObject FacturaConOpciones(string formaPago = "01") => new()
    {
        ["concepto"] = "5",
        ["clienteCodigo"] = "CLI1",
        ["fecha"] = "2026-12-02",
        ["formaPago"] = formaPago,
        ["usoCfdi"] = "G03",
        ["regimenFiscal"] = "601",
        ["movimientos"] = new JsonArray(new JsonObject { ["productoCodigo"] = "PR1", ["unidades"] = 1, ["precio"] = 10 }),
    };

    private Task<HttpResponseMessage> EnviarFacturaAsync(JsonObject factura) =>
        _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", factura);

    private async Task ComprobarRechazoAsync(HttpResponseMessage respuesta, string textoEsperado)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains(textoEsperado));
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo is Operaciones.DocumentoCrear or Operaciones.DocumentoCrearConOpciones or Operaciones.AbonoCrear);
    }

    [Fact]
    public async Task CrearDocumento_SinOpciones_UsaLaOperacionDeSiempre()
    {
        await EnviarFacturaAsync(FacturaConOpciones());

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
        Assert.False(creacion.Payload.TryGetProperty("idMoneda", out _));
    }

    [Fact]
    public async Task CrearDocumento_EnOtraMoneda_MandaMonedaYTipoDeCambio()
    {
        var factura = FacturaConOpciones();
        factura["idMoneda"] = 2;
        factura["tipoCambio"] = 18.5m;

        var respuesta = await EnviarFacturaAsync(factura);

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrearConOpciones).Payload;
        Assert.Equal(2, creacion.GetProperty("idMoneda").GetInt32());
        Assert.Equal(18.5m, creacion.GetProperty("tipoCambio").GetDecimal());
    }

    [Fact]
    public async Task CrearDocumento_OtraMonedaSinTipoDeCambio_Responde422()
    {
        var factura = FacturaConOpciones();
        factura["idMoneda"] = 2;

        var respuesta = await EnviarFacturaAsync(factura);

        await ComprobarRechazoAsync(respuesta, "tipoCambio es obligatorio");
    }

    [Fact]
    public async Task CrearDocumento_PesosConTipoDeCambio_Responde422()
    {
        var factura = FacturaConOpciones();
        factura["tipoCambio"] = 18.5m;

        var respuesta = await EnviarFacturaAsync(factura);

        await ComprobarRechazoAsync(respuesta, "solo se envía con una moneda distinta");
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-2")]
    [InlineData("USD")]
    public async Task CrearDocumento_IdMonedaInvalido_Responde422(string idMoneda)
    {
        var factura = FacturaConOpciones();
        factura["idMoneda"] = idMoneda;

        var respuesta = await EnviarFacturaAsync(factura);

        await ComprobarRechazoAsync(respuesta, "idMoneda debe ser");
    }

    [Fact]
    public async Task CrearDocumento_OtraMonedaSinPrecio_Responde422()
    {
        var factura = FacturaConOpciones();
        factura["idMoneda"] = 2;
        factura["tipoCambio"] = 18.5m;
        factura["movimientos"]![0]!.AsObject().Remove("precio");

        var respuesta = await EnviarFacturaAsync(factura);

        await ComprobarRechazoAsync(respuesta, "precio es obligatorio");
    }

    [Fact]
    public async Task CrearDocumento_MetodoPpdConFormaDePago99_LoManda()
    {
        var factura = FacturaConOpciones("99");
        factura["metodoPago"] = "ppd";

        var respuesta = await EnviarFacturaAsync(factura);

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrearConOpciones).Payload;
        Assert.Equal("PPD", creacion.GetProperty("metodoPago").GetString());
    }

    [Theory]
    [InlineData("PPD", "03", "la forma de pago es 99")]
    [InlineData("PUE", "99", "no puede ser 99")]
    [InlineData("CONTADO", "03", "PUE o PPD")]
    public async Task CrearDocumento_MetodoYFormaDePagoIncompatibles_Responde422(string metodoPago, string formaPago, string textoEsperado)
    {
        var factura = FacturaConOpciones(formaPago);
        factura["metodoPago"] = metodoPago;

        var respuesta = await EnviarFacturaAsync(factura);

        await ComprobarRechazoAsync(respuesta, textoEsperado);
    }

    [Fact]
    public async Task CrearDocumento_ConRelacionDeSustitucion_MandaTipoYUuids()
    {
        var factura = FacturaConOpciones();
        factura["relacion"] = new JsonObject { ["tipo"] = "04", ["uuids"] = new JsonArray("aaaaaaaa-0000-4000-8000-000000000001") };

        var respuesta = await EnviarFacturaAsync(factura);

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var relacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrearConOpciones).Payload.GetProperty("relacion");
        Assert.Equal("04", relacion.GetProperty("tipo").GetString());
        Assert.Equal("AAAAAAAA-0000-4000-8000-000000000001", relacion.GetProperty("uuids")[0].GetString());
    }

    [Theory]
    [InlineData("08", "aaaaaaaa-0000-4000-8000-000000000001", "relacion.tipo")]
    [InlineData("04", "no-es-uuid", "no es un UUID")]
    public async Task CrearDocumento_RelacionInvalida_Responde422(string tipo, string uuid, string textoEsperado)
    {
        var factura = FacturaConOpciones();
        factura["relacion"] = new JsonObject { ["tipo"] = tipo, ["uuids"] = new JsonArray(uuid) };

        var respuesta = await EnviarFacturaAsync(factura);

        await ComprobarRechazoAsync(respuesta, textoEsperado);
    }

    [Fact]
    public async Task CrearDocumento_ConOpcionesYWorkerAnterior_PideActualizarElWorker()
    {
        _worker.OperacionesNoImplementadas.Add(Operaciones.DocumentoCrearConOpciones);
        var factura = FacturaConOpciones();
        factura["idMoneda"] = 2;
        factura["tipoCambio"] = 18.5m;

        var respuesta = await EnviarFacturaAsync(factura);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("versión anterior"));
    }

    private static JsonObject Abono(params (long DocumentoId, decimal Importe)[] facturas) => new()
    {
        ["clienteCodigo"] = "CLI1",
        ["fecha"] = "2026-12-02",
        ["formaPago"] = "03",
        ["facturas"] = new JsonArray(facturas.Select(factura => (JsonNode)new JsonObject { ["documentoId"] = factura.DocumentoId, ["importe"] = factura.Importe }).ToArray()),
    };

    private Task<HttpResponseMessage> EnviarAbonoAsync(string ruta, JsonObject abono) =>
        _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/{ruta}/crear", abono);

    private async Task ComprobarAbonoRechazadoAsync(HttpResponseMessage respuesta, string textoEsperado)
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains(textoEsperado));
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.AbonoCrear);
    }

    [Fact]
    public async Task CrearPago_FacturaExistente_MandaElAbonoConElConceptoPorOmision()
    {
        var factura = await CrearDocumentoAsync();

        var respuesta = await EnviarAbonoAsync("pagos", Abono((factura, 100m)));

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var abono = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.AbonoCrear).Payload;
        Assert.Equal("10", abono.GetProperty("concepto").GetString());
        Assert.Equal(100m, abono.GetProperty("importe").GetDecimal());
        Assert.Equal(7, abono.GetProperty("facturas")[0].GetProperty("folio").GetInt64());
        Assert.False(abono.TryGetProperty("tipoRelacion", out _));
    }

    [Fact]
    public async Task CrearPago_Creado_SePuedeTimbrarConSuId()
    {
        var factura = await CrearDocumentoAsync();
        var creado = await EnviarAbonoAsync("pagos", Abono((factura, 100m)));
        var id = (await creado.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();

        var timbrado = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        Assert.Equal(HttpStatusCode.OK, timbrado.StatusCode);
        var emision = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoEmitir).Payload;
        Assert.Equal("10", emision.GetProperty("concepto").GetString());
        Assert.Equal(3, emision.GetProperty("folio").GetInt64());
    }

    [Fact]
    public async Task CrearPago_DocumentoInexistente_Responde422()
    {
        var respuesta = await EnviarAbonoAsync("pagos", Abono((9999, 100m)));

        await ComprobarAbonoRechazadoAsync(respuesta, "no existe el documento 9999");
    }

    [Fact]
    public async Task CrearPago_FacturaRepetida_Responde422()
    {
        var factura = await CrearDocumentoAsync();

        var respuesta = await EnviarAbonoAsync("pagos", Abono((factura, 50m), (factura, 50m)));

        await ComprobarAbonoRechazadoAsync(respuesta, "está repetido");
    }

    [Fact]
    public async Task CrearPago_ImporteMenorQueLaSuma_Responde422()
    {
        var factura = await CrearDocumentoAsync();
        var pago = Abono((factura, 100m));
        pago["importe"] = 60m;

        var respuesta = await EnviarAbonoAsync("pagos", pago);

        await ComprobarAbonoRechazadoAsync(respuesta, "menor que la suma");
    }

    [Fact]
    public async Task CrearPago_FormaDePago99_Responde422()
    {
        var factura = await CrearDocumentoAsync();
        var pago = Abono((factura, 100m));
        pago["formaPago"] = "99";

        var respuesta = await EnviarAbonoAsync("pagos", pago);

        await ComprobarAbonoRechazadoAsync(respuesta, "no puede ser 99");
    }

    [Fact]
    public async Task CrearPago_MismaReferencia_DevuelveElMismoPago()
    {
        var factura = await CrearDocumentoAsync();
        var pago = Abono((factura, 100m));
        pago["referencia"] = "PAGO-1";

        var primero = await EnviarAbonoAsync("pagos", pago);
        var segundo = await EnviarAbonoAsync("pagos", pago);

        var tareaPrimero = (await primero.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tareaId").GetString();
        var tareaSegundo = (await segundo.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tareaId").GetString();
        Assert.Equal(tareaPrimero, tareaSegundo);
    }

    [Fact]
    public async Task CrearPago_MismaReferenciaConOtroImporte_Responde409()
    {
        var factura = await CrearDocumentoAsync();
        var pago = Abono((factura, 100m));
        pago["referencia"] = "PAGO-2";
        await EnviarAbonoAsync("pagos", pago);
        pago["importe"] = 150m;

        var respuesta = await EnviarAbonoAsync("pagos", pago);

        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
    }

    [Fact]
    public async Task CrearPago_WorkerAnterior_PideActualizarElWorker()
    {
        _worker.OperacionesNoImplementadas.Add(Operaciones.AbonoCrear);
        var factura = await CrearDocumentoAsync();

        var respuesta = await EnviarAbonoAsync("pagos", Abono((factura, 100m)));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("versión anterior"));
    }

    [Fact]
    public async Task CrearNotaCredito_SinConcepto_Responde422()
    {
        var factura = await CrearDocumentoAsync();

        var respuesta = await EnviarAbonoAsync("notas-credito", Abono((factura, 100m)));

        await ComprobarAbonoRechazadoAsync(respuesta, "Concepto");
    }

    [Fact]
    public async Task CrearNotaCredito_SinTipoDeRelacion_UsaLa01()
    {
        var factura = await CrearDocumentoAsync();
        var nota = Abono((factura, 100m));
        nota["concepto"] = "8";

        var respuesta = await EnviarAbonoAsync("notas-credito", nota);

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var abono = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.AbonoCrear).Payload;
        Assert.Equal("01", abono.GetProperty("tipoRelacion").GetString());
    }

    [Fact]
    public async Task CrearNotaCredito_ConUsoCfdi_ActualizaElUsoDelCliente()
    {
        var factura = await CrearDocumentoAsync();
        var nota = Abono((factura, 100m));
        nota["concepto"] = "8";
        nota["usoCfdi"] = "G02";
        _worker.Ordenes.Clear();

        await EnviarAbonoAsync("notas-credito", nota);

        var actualizacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.ClienteActualizar).Payload;
        Assert.Equal("G02", actualizacion.GetProperty("usoCfdi").GetString());
    }

    private static object FacturaConReferencia(string referencia, int unidades = 1) => new
    {
        concepto = "5",
        clienteCodigo = "CLI1",
        fecha = "2026-11-25",
        formaPago = "01",
        usoCfdi = "G03",
        regimenFiscal = "601",
        referencia,
        movimientos = new[] { new { productoCodigo = "PR1", unidades, precio = 10 } },
    };

    [Fact]
    public async Task CrearDocumento_ConReferenciaEIdempotencyKey_UsaLaReferenciaComoLlave()
    {
        using var solicitud = new HttpRequestMessage(HttpMethod.Post, $"/api/empresas/{Empresa1}/documentos/crear")
        {
            Content = JsonContent.Create(FacturaConReferencia("FAC-0002")),
        };
        solicitud.Headers.Add("Idempotency-Key", "llave-del-sistema-1");

        await _http.SendAsync(solicitud);

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
        Assert.Equal("referencia:EMPRESA1:FAC-0002:documento", creacion.Llave);
    }

    [Fact]
    public async Task CrearDocumento_MismaReferenciaConYSinIdempotencyKey_DevuelveLaMismaFactura()
    {
        using var conLlave = new HttpRequestMessage(HttpMethod.Post, $"/api/empresas/{Empresa1}/documentos/crear")
        {
            Content = JsonContent.Create(FacturaConReferencia("FAC-0003")),
        };
        conLlave.Headers.Add("Idempotency-Key", "llave-del-sistema-2");
        var primera = await _http.SendAsync(conLlave);

        var segunda = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("FAC-0003"));

        Assert.Equal(HttpStatusCode.Created, primera.StatusCode);
        Assert.Equal(HttpStatusCode.Created, segunda.StatusCode);
        var tareaPrimera = (await primera.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tareaId").GetString();
        var tareaSegunda = (await segunda.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tareaId").GetString();
        Assert.Equal(tareaPrimera, tareaSegunda);
    }

    [Fact]
    public async Task CrearDocumento_MismaReferenciaConOtrosDatos_Responde409()
    {
        await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("FAC-0004"));

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("FAC-0004", unidades: 3));

        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
        Assert.Equal(CodigosError.Conflicto, (await LeerErrorAsync(respuesta)).Codigo);
    }

    [Fact]
    public async Task CrearDocumento_ReferenciaDeMasDe20Caracteres_Responde422SinMandarLaOrden()
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("SINPRECIO-20261201-0001"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains("Referencia admite hasta 20 caracteres", (await LeerErrorAsync(respuesta)).Detalles);
        Assert.Empty(_worker.Ordenes);
    }

    [Fact]
    public async Task CrearDocumento_ReferenciaEnMinusculas_UsaLaMismaLlaveQueEnMayusculas()
    {
        await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("fac-0006"));

        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
        Assert.Equal("referencia:EMPRESA1:FAC-0006:documento", creacion.Llave);
        Assert.Equal("FAC-0006", creacion.Payload.GetProperty("referencia").GetString());
    }

    [Fact]
    public async Task CrearDocumento_MismaReferenciaYaTimbrada_DevuelveElUuidActual()
    {
        await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("FAC-0007"));
        _worker.UuidDelDocumento = "CCCCCCCC-0000-4000-8000-000000000003";

        var repetida = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("FAC-0007"));

        Assert.Equal(HttpStatusCode.Created, repetida.StatusCode);
        var cuerpo = await repetida.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("CCCCCCCC-0000-4000-8000-000000000003", cuerpo.GetProperty("resultado").GetProperty("uuid").GetString());
        Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoLeer);
    }

    [Fact]
    public async Task CrearDocumento_PrimeraVez_NoVuelveALeerLaFactura()
    {
        await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", FacturaConReferencia("FAC-0008"));

        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoLeer);
    }

    [Fact]
    public async Task Timbrar_SinUuid_Responde422YNoDiceTimbrada()
    {
        var id = await CrearDocumentoAsync();
        _worker.UuidAlTimbrar = null;

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        var error = await LeerErrorAsync(respuesta);
        Assert.Equal(CodigosError.OperacionFallida, error.Codigo);
        Assert.Contains(error.Detalles, detalle => detalle.Contains("no tiene UUID"));
    }

    [Fact]
    public async Task Timbrar_ConCertificadoDePruebas_DevuelveAmbientePruebas()
    {
        var id = await CrearDocumentoAsync();
        _worker.UuidAlTimbrar = "00000000-bb97-4d76-aa4a-db14742f57bb";

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("timbrada", cuerpo.GetProperty("estado").GetString());
        Assert.Equal("pruebas", cuerpo.GetProperty("ambiente").GetString());
    }

    [Fact]
    public async Task Timbrar_ConUuidDelSat_DevuelveAmbienteProduccion()
    {
        var id = await CrearDocumentoAsync();

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("produccion", cuerpo.GetProperty("ambiente").GetString());
    }

    private async Task<JsonElement> CrearEnvioAsync(long idCliente, string calle)
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{idCliente}/direcciones/crear", new { tipoDireccion = 1, calle, codigoPostal = "64000", pais = "México" });
        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        return (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("resultado");
    }

    [Fact]
    public async Task CrearDireccion_DosDeEnvio_CadaUnaConSuDireccionId()
    {
        var id = await CrearClienteAsync();

        var primera = await CrearEnvioAsync(id, "Av. Constitución 200");
        var segunda = await CrearEnvioAsync(id, "Calle Hidalgo 15");

        Assert.NotEqual(primera.GetProperty("direccionId").GetInt64(), segunda.GetProperty("direccionId").GetInt64());
        Assert.False(segunda.TryGetProperty("idDireccion", out _));
        Assert.Equal(2, _worker.ListaDirecciones.Count(direccion => direccion["tipo"]!.GetValue<int>() == 1));
    }

    [Fact]
    public async Task CrearDireccion_SegundaFiscal_Responde409ConElMotivoDelSat()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{id}/direcciones/crear", new { tipoDireccion = 0, codigoPostal = "64000", pais = "México" });

        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("solo puede tener uno"));
    }

    [Fact]
    public async Task LeerDirecciones_SoloEnvio_DevuelveTodasConSuDireccionId()
    {
        var id = await CrearClienteAsync();
        await CrearEnvioAsync(id, "Av. Constitución 200");
        await CrearEnvioAsync(id, "Calle Hidalgo 15");

        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/clientes/{id}/direcciones/consultar?tipoDireccion=1");

        var direcciones = respuesta.GetProperty("resultado");
        Assert.Equal(2, direcciones.GetArrayLength());
        Assert.All(direcciones.EnumerateArray(), direccion => Assert.True(direccion.GetProperty("direccionId").GetInt64() > 0));
    }

    [Fact]
    public async Task LeerDirecciones_MismaDireccion_ConservaElMismoDireccionId()
    {
        var id = await CrearClienteAsync();
        var creada = await CrearEnvioAsync(id, "Av. Constitución 200");

        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/clientes/{id}/direcciones/consultar?tipoDireccion=1");

        Assert.Equal(creada.GetProperty("direccionId").GetInt64(), respuesta.GetProperty("resultado")[0].GetProperty("direccionId").GetInt64());
    }

    [Fact]
    public async Task ActualizarDireccion_PorDireccionId_CambiaSoloEsaDireccion()
    {
        var id = await CrearClienteAsync();
        var primera = await CrearEnvioAsync(id, "Av. Constitución 200");
        var segunda = await CrearEnvioAsync(id, "Calle Hidalgo 15");

        var respuesta = await _http.PatchAsJsonAsync($"/api/clientes/{id}/direcciones/actualizar", new { direccionId = segunda.GetProperty("direccionId").GetInt64(), calle = "Calle Juárez 8" });

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var calles = _worker.ListaDirecciones.Where(direccion => direccion["tipo"]!.GetValue<int>() == 1).Select(direccion => direccion["calle"]!.GetValue<string>()).ToList();
        Assert.Equal(["Av. Constitución 200", "Calle Juárez 8"], calles);
        var actualizacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DireccionActualizar).Payload;
        Assert.Equal("64000", actualizacion.GetProperty("codigoPostal").GetString());
        Assert.NotEqual(primera.GetProperty("direccionId").GetInt64(), segunda.GetProperty("direccionId").GetInt64());
    }

    [Fact]
    public async Task ActualizarDireccion_EnvioSinDireccionIdConVarias_Responde422()
    {
        var id = await CrearClienteAsync();
        await CrearEnvioAsync(id, "Av. Constitución 200");
        await CrearEnvioAsync(id, "Calle Hidalgo 15");

        var respuesta = await _http.PatchAsJsonAsync($"/api/clientes/{id}/direcciones/actualizar", new { tipoDireccion = 1, calle = "Calle Juárez 8" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("indique en direccionId"));
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo is Operaciones.DireccionCrear or Operaciones.DireccionActualizar && orden.Payload.GetProperty("tipo").GetInt32() == 1);
    }

    [Fact]
    public async Task ActualizarDireccion_DireccionIdDeOtroCliente_Responde422()
    {
        var id = await CrearClienteAsync();
        var otro = await CrearClienteAsync("CLI2");
        var ajena = await CrearEnvioAsync(otro, "Calle Hidalgo 15");

        var respuesta = await _http.PatchAsJsonAsync($"/api/clientes/{id}/direcciones/actualizar", new { direccionId = ajena.GetProperty("direccionId").GetInt64(), calle = "Calle Juárez 8" });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.DireccionActualizar);
    }

    [Fact]
    public async Task CrearDocumento_ConDireccionEnvioId_MandaLaDireccionDeComercial()
    {
        var id = await CrearClienteAsync();
        await CrearEnvioAsync(id, "Av. Constitución 200");
        var segunda = await CrearEnvioAsync(id, "Calle Hidalgo 15");
        var idEnComercial = _worker.ListaDirecciones.Last()["idDireccion"]!.GetValue<int>();

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteId = id,
            fecha = "2026-12-01",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            direccionEnvioId = segunda.GetProperty("direccionId").GetInt64(),
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10 } },
        });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var creacion = Assert.Single(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear).Payload;
        Assert.Equal(idEnComercial, creacion.GetProperty("idDireccionEnvio").GetInt32());
    }

    [Fact]
    public async Task CrearDocumento_DireccionEnvioIdInexistente_Responde422SinCrear()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{Empresa1}/documentos/crear", new
        {
            concepto = "5",
            clienteId = id,
            fecha = "2026-12-01",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            direccionEnvioId = 9999,
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 10 } },
        });

        Assert.Equal(HttpStatusCode.UnprocessableEntity, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.StartsWith("Dirección de envío"));
        Assert.DoesNotContain(_worker.Ordenes, orden => orden.Tipo == Operaciones.DocumentoCrear);
    }

    [Fact]
    public async Task CrearDireccion_WorkerAnteriorConEnvioExistente_Responde409()
    {
        _worker.SinVariasDirecciones = true;
        var id = await CrearClienteAsync();
        await CrearEnvioAsync(id, "Av. Constitución 200");

        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{id}/direcciones/crear", new { tipoDireccion = 1, codigoPostal = "64000", pais = "México" });

        Assert.Equal(HttpStatusCode.Conflict, respuesta.StatusCode);
        Assert.Contains((await LeerErrorAsync(respuesta)).Detalles, detalle => detalle.Contains("actualice el worker"));
    }

    [Fact]
    public async Task LeerDirecciones_WorkerAnterior_LeeCadaTipoComoAntes()
    {
        _worker.SinVariasDirecciones = true;
        var id = await CrearClienteAsync();

        var respuesta = await _http.GetFromJsonAsync<JsonElement>($"/api/clientes/{id}/direcciones/consultar");

        Assert.Equal(1, respuesta.GetProperty("resultado").GetArrayLength());
        Assert.Equal(2, _worker.Ordenes.Count(orden => orden.Tipo == Operaciones.DireccionLeer));
    }

    [Fact]
    public async Task CrearDireccion_ConTipoDireccion_AceptaElNombreDeMontek()
    {
        var id = await CrearClienteAsync();

        var respuesta = await _http.PostAsJsonAsync($"/api/clientes/{id}/direcciones/crear", new { tipoDireccion = 1, codigoPostal = "42501", pais = "México" });

        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        Assert.True(_worker.Direcciones.ContainsKey(("CLI1", 1)));
    }

    [Fact]
    public void EncolarSinDuplicar_MismaOrdenPendiente_DevuelveLaMismaTarea()
    {
        var primera = _almacen.EncolarSinDuplicar(_clienteId, "EMPRESA1", Operaciones.DocumentoEmitir, """{"folio":1}""");

        var segunda = _almacen.EncolarSinDuplicar(_clienteId, "EMPRESA1", Operaciones.DocumentoEmitir, """{ "folio": 1 }""");

        Assert.Equal(primera.Id, segunda.Id);
        Assert.True(segunda.Repetida);
    }

    [Fact]
    public void EncolarSinDuplicar_MismaOrdenYaTerminada_CreaOtraTarea()
    {
        var primera = _almacen.EncolarSinDuplicar(_clienteId, "EMPRESA1", Operaciones.DocumentoEmitir, """{"folio":2}""");
        var tomada = _almacen.TomarTarea(_clienteId, "EMPRESA1", "worker1");
        _almacen.RegistrarResultado(_clienteId, tomada!.Id, "worker1", new ResultadoTarea(true, null, null, null));

        var segunda = _almacen.EncolarSinDuplicar(_clienteId, "EMPRESA1", Operaciones.DocumentoEmitir, """{"folio":2}""");

        Assert.NotEqual(primera.Id, segunda.Id);
        Assert.False(segunda.Repetida);
    }
}
