using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acusa.Contrato;
using Acusa.Orquestador;
using Acusa.Orquestador.Facturacion;
using Acusa.Orquestador.PacPruebas;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Acusa.Sdk.Tests;

public sealed class PacPruebasTests : IDisposable
{
    private const string UuidFactura = "00000000-1111-4111-8111-000000000001";
    private const string UuidNota = "00000000-2222-4222-8222-000000000002";
    private const string UuidPago = "00000000-3333-4333-8333-000000000003";

    private sealed class WorkerConXml : IEjecutorOrdenes
    {
        private int _ultimoFolio;

        public Dictionary<long, (string Uuid, string Xml)> Timbrados { get; } = [];

        public List<string> Tipos { get; } = [];

        public Task<ResultadoOrden> EncolarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct) =>
            Task.FromResult(new ResultadoOrden(false, null, null, null, true, "tarea"));

        public Task<ResultadoOrden> EjecutarAsync(string clienteId, string empresa, string tipo, object payload, string? llave, CancellationToken ct)
        {
            Tipos.Add(tipo);
            var datos = JsonSerializer.SerializeToElement(payload);
            if (tipo is Operaciones.DocumentoCrear or Operaciones.DocumentoCrearConOpciones)
            {
                _ultimoFolio++;
                return Correcto(new { id = 40 + _ultimoFolio, concepto = datos.GetProperty("concepto").GetString(), serie = (string?)null, folio = _ultimoFolio });
            }

            if (tipo == Operaciones.DocumentoEmitir)
            {
                return Correcto(new { uuid = Timbrados[datos.GetProperty("folio").GetInt64()].Uuid });
            }

            if (tipo == Operaciones.DocumentoObtenerArchivo)
            {
                var xml = Timbrados[datos.GetProperty("folio").GetInt64()].Xml;
                return Correcto(new { archivos = new[] { new { tipo = "xml", base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(xml)) } } });
            }

            return Correcto(new { ok = true });
        }

        private static Task<ResultadoOrden> Correcto(object datos) =>
            Task.FromResult(new ResultadoOrden(true, JsonSerializer.SerializeToElement(datos), null, null, false, "tarea"));
    }

    private sealed class FacturamaSimulado : HttpMessageHandler
    {
        private int _timbrados;

        public List<(HttpMethod Metodo, string Ruta, JsonNode? Cuerpo, string? Autorizacion)> Solicitudes { get; } = [];

        public string? RechazoAlTimbrar { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage solicitud, CancellationToken cancellationToken)
        {
            JsonNode? cuerpo = null;
            if (solicitud.Content is not null)
            {
                cuerpo = JsonNode.Parse(await solicitud.Content.ReadAsStringAsync(cancellationToken));
            }

            Solicitudes.Add((solicitud.Method, solicitud.RequestUri!.PathAndQuery, cuerpo, solicitud.Headers.Authorization?.ToString()));
            if (solicitud.Method == HttpMethod.Post && RechazoAlTimbrar is not null)
            {
                return Json(HttpStatusCode.BadRequest, new { Message = "La solicitud no es válida.", ModelState = new Dictionary<string, string[]> { ["Receiver.Rfc"] = [RechazoAlTimbrar] } });
            }

            if (solicitud.Method == HttpMethod.Post)
            {
                _timbrados++;
                return Json(HttpStatusCode.Created, new { Id = $"fact-{_timbrados}", Status = "active", Complement = new { TaxStamp = new { Uuid = $"pac-uuid-{_timbrados}" } } });
            }

            return Json(HttpStatusCode.OK, new { Status = "canceled", Uuid = "pac-uuid-1" });
        }

        private static HttpResponseMessage Json(HttpStatusCode estado, object datos) =>
            new(estado) { Content = new StringContent(JsonSerializer.Serialize(datos), Encoding.UTF8, "application/json") };
    }

    private readonly string _base = Path.Combine(Path.GetTempPath(), $"acusa-pac-{Guid.NewGuid():N}.db");
    private readonly WebApplicationFactory<Acusa.Orquestador.Seguridad> _fabrica;
    private readonly WorkerConXml _worker = new();
    private readonly FacturamaSimulado _facturama = new();
    private readonly HttpClient _http;
    private readonly Dictionary<string, long> _empresas;

    public PacPruebasTests()
    {
        _fabrica = new WebApplicationFactory<Acusa.Orquestador.Seguridad>().WithWebHostBuilder(constructor =>
        {
            constructor.UseSetting("Orquestador:BaseDatos", _base);
            constructor.UseSetting("Orquestador:SecretoJwt", "secreto-de-prueba-con-mas-de-32-caracteres!!");
            constructor.UseSetting("Orquestador:ClaveAdmin", "clave-admin-de-prueba-16+");
            constructor.UseSetting("Orquestador:PacPruebasUrl", "https://facturama.prueba");
            constructor.UseSetting("Orquestador:PacPruebasUsuario", "usuario-sandbox");
            constructor.UseSetting("Orquestador:PacPruebasClave", "valor-de-ejemplo");
            constructor.UseSetting("Orquestador:PacPruebasEmpresas", "EMPRESA1");
            constructor.ConfigureTestServices(servicios =>
            {
                servicios.AddSingleton<IEjecutorOrdenes>(_worker);
                servicios.AddHttpClient(EspejoPacPruebas.NombreCliente).ConfigurePrimaryHttpMessageHandler(() => _facturama);
            });
        });
        _http = _fabrica.CreateClient();
        var almacen = _fabrica.Services.GetRequiredService<Almacen>();
        var clienteId = almacen.CrearCliente("Cliente de prueba");
        almacen.AgregarEmpresa(clienteId, "EMPRESA1");
        almacen.AgregarEmpresa(clienteId, "EMPRESA2");
        _empresas = almacen.EmpresasConId(clienteId).ToDictionary(empresa => empresa.Nombre, empresa => empresa.Id);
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
        }
    }

    [Fact]
    public void Traducir_FacturaConIva_ArmaLaPartidaConImpuestoYTotal()
    {
        var traduccion = CfdiParaFacturama.Traducir(Factura(), _ => null);

        var cuerpo = Assert.IsType<JsonObject>(traduccion.Cuerpo);
        Assert.Equal("I", cuerpo["CfdiType"]!.GetValue<string>());
        Assert.Equal("PPD", cuerpo["PaymentMethod"]!.GetValue<string>());
        Assert.Equal("URE180429TM6", cuerpo["Receiver"]!["Rfc"]!.GetValue<string>());
        var partida = cuerpo["Items"]!.AsArray().Single()!;
        Assert.Equal(100m, partida["Subtotal"]!.GetValue<decimal>());
        Assert.Equal(116m, partida["Total"]!.GetValue<decimal>());
        Assert.Equal("IVA", partida["Taxes"]![0]!["Name"]!.GetValue<string>());
        Assert.Equal(0.16m, partida["Taxes"]![0]!["Rate"]!.GetValue<decimal>());
    }

    [Fact]
    public void Traducir_NotaRelacionada_UsaElUuidDelPac()
    {
        var enElPac = new Dictionary<string, string> { [UuidFactura] = "pac-uuid-1" };

        var traduccion = CfdiParaFacturama.Traducir(Nota(UuidFactura), enElPac.GetValueOrDefault);

        var relacion = traduccion.Cuerpo!["Relations"]!;
        Assert.Equal("01", relacion["Type"]!.GetValue<string>());
        Assert.Equal("pac-uuid-1", relacion["Cfdis"]![0]!["Uuid"]!.GetValue<string>());
        Assert.Equal("2", traduccion.Cuerpo["NameId"]!.GetValue<string>());
    }

    [Fact]
    public void Traducir_RelacionQueNoEstaEnElPac_ExplicaQueFaltaTimbrarla()
    {
        var traduccion = CfdiParaFacturama.Traducir(Nota(UuidFactura), _ => null);

        Assert.Null(traduccion.Cuerpo);
        Assert.Contains(UuidFactura, traduccion.Problema);
    }

    [Fact]
    public void Traducir_Pago_ArmaElComplementoConElUuidDelPac()
    {
        var traduccion = CfdiParaFacturama.Traducir(Pago(UuidFactura), _ => "pac-uuid-1");

        var cuerpo = traduccion.Cuerpo!;
        Assert.Null(cuerpo["Items"]);
        Assert.Null(cuerpo["PaymentForm"]);
        var pago = cuerpo["Complemento"]!["Payments"]![0]!;
        Assert.Equal(50m, pago["Amount"]!.GetValue<decimal>());
        var documento = pago["RelatedDocuments"]![0]!;
        Assert.Equal("pac-uuid-1", documento["Uuid"]!.GetValue<string>());
        Assert.Equal(116m, documento["PreviousBalanceAmount"]!.GetValue<decimal>());
        Assert.Equal(66m, documento["ImpSaldoInsoluto"]!.GetValue<decimal>());
    }

    [Fact]
    public void Traducir_GlobalConInformacionGlobal_EnviaPeriodicidadMesesYAno()
    {
        var traduccion = CfdiParaFacturama.Traducir(Factura(informacionGlobal: true), _ => null);

        var global = traduccion.Cuerpo!["GlobalInformation"]!;
        Assert.Equal("04", global["Periodicity"]!.GetValue<string>());
        Assert.Equal("12", global["Months"]!.GetValue<string>());
        Assert.Equal("2026", global["Year"]!.GetValue<string>());
    }

    [Fact]
    public async Task Timbrar_EmpresaConPacDePruebas_RepiteElCfdiYDevuelveElUuidDelPac()
    {
        var id = await CrearDocumentoAsync("EMPRESA1", UuidFactura, Factura());

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(UuidFactura, cuerpo.GetProperty("uuid").GetString());
        var pac = cuerpo.GetProperty("pacPruebas");
        Assert.Equal("timbrada", pac.GetProperty("estado").GetString());
        Assert.Equal("pac-uuid-1", pac.GetProperty("uuid").GetString());
        var solicitud = Assert.Single(_facturama.Solicitudes);
        Assert.Equal("/3/cfdis", solicitud.Ruta);
        Assert.StartsWith("Basic ", solicitud.Autorizacion);
    }

    [Fact]
    public async Task Timbrar_EmpresaSinPacDePruebas_NoLlamaAlPacNiAgregaElCampo()
    {
        var id = await CrearDocumentoAsync("EMPRESA2", UuidFactura, Factura());

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(cuerpo.TryGetProperty("pacPruebas", out _));
        Assert.Empty(_facturama.Solicitudes);
    }

    [Fact]
    public async Task Timbrar_NotaDeUnaFacturaYaRepetida_MandaElUuidDelPacDeLaFactura()
    {
        var factura = await CrearDocumentoAsync("EMPRESA1", UuidFactura, Factura());
        await _http.PostAsync($"/api/documentos/{factura}/timbrar", null);
        var nota = await CrearDocumentoAsync("EMPRESA1", UuidNota, Nota(UuidFactura));

        var respuesta = await _http.PostAsync($"/api/documentos/{nota}/timbrar", null);

        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("pac-uuid-2", cuerpo.GetProperty("pacPruebas").GetProperty("uuid").GetString());
        Assert.Equal("pac-uuid-1", _facturama.Solicitudes[^1].Cuerpo!["Relations"]!["Cfdis"]![0]!["Uuid"]!.GetValue<string>());
    }

    [Fact]
    public async Task Timbrar_PacRechazaElCfdi_ElTimbradoSigueBienYExplicaElError()
    {
        _facturama.RechazoAlTimbrar = "El RFC del receptor no existe en la lista de RFC inscritos.";
        var id = await CrearDocumentoAsync("EMPRESA1", UuidFactura, Factura());

        var respuesta = await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var pac = (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pacPruebas");
        Assert.Equal("error", pac.GetProperty("estado").GetString());
        Assert.Contains("lista de RFC inscritos", pac.GetProperty("detalle").GetString());
    }

    [Fact]
    public async Task Cancelar_DocumentoRepetidoEnElPac_CancelaTambienAhiConElMismoMotivo()
    {
        var id = await CrearDocumentoAsync("EMPRESA1", UuidFactura, Factura());
        await _http.PostAsync($"/api/documentos/{id}/timbrar", null);

        var respuesta = await _http.PostAsJsonAsync($"/api/documentos/{id}/cancelar", new { motivo = "02" });

        Assert.Equal(HttpStatusCode.OK, respuesta.StatusCode);
        var pac = (await respuesta.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pacPruebas");
        Assert.Equal("cancelada", pac.GetProperty("estado").GetString());
        var cancelacion = _facturama.Solicitudes[^1];
        Assert.Equal(HttpMethod.Delete, cancelacion.Metodo);
        Assert.Equal("/cfdi/fact-1?type=issued&motive=02", cancelacion.Ruta);
    }

    [Fact]
    public async Task Cancelar_SustitucionConMotivo01_MandaElUuidSustitutoDelPac()
    {
        var original = await CrearDocumentoAsync("EMPRESA1", UuidFactura, Factura());
        await _http.PostAsync($"/api/documentos/{original}/timbrar", null);
        var sustituta = await CrearDocumentoAsync("EMPRESA1", UuidPago, Factura(folio: "9"));
        await _http.PostAsync($"/api/documentos/{sustituta}/timbrar", null);

        await _http.PostAsJsonAsync($"/api/documentos/{original}/cancelar", new { motivo = "01", uuidSustituto = UuidPago });

        Assert.Equal("/cfdi/fact-1?type=issued&motive=01&uuidReplacement=pac-uuid-2", _facturama.Solicitudes[^1].Ruta);
    }

    private async Task<long> CrearDocumentoAsync(string empresa, string uuid, string xml)
    {
        var respuesta = await _http.PostAsJsonAsync($"/api/empresas/{_empresas[empresa]}/documentos/crear", new
        {
            concepto = "5",
            clienteCodigo = "CLI1",
            fecha = "2026-12-10",
            formaPago = "01",
            usoCfdi = "G03",
            regimenFiscal = "601",
            movimientos = new[] { new { productoCodigo = "PR1", unidades = 1, precio = 100 } },
        });
        Assert.Equal(HttpStatusCode.Created, respuesta.StatusCode);
        var cuerpo = await respuesta.Content.ReadFromJsonAsync<JsonElement>();
        var folio = cuerpo.GetProperty("resultado").GetProperty("folio").GetInt64();
        _worker.Timbrados[folio] = (uuid, xml);
        return cuerpo.GetProperty("id").GetInt64();
    }

    private static string Factura(bool informacionGlobal = false, string folio = "2")
    {
        var global = string.Empty;
        if (informacionGlobal)
        {
            global = """<cfdi:InformacionGlobal Periodicidad="04" Meses="12" Año="2026"/>""";
        }

        return $"""
            <?xml version="1.0" encoding="utf-8"?>
            <cfdi:Comprobante xmlns:cfdi="http://www.sat.gob.mx/cfd/4" Version="4.0" Folio="{folio}" Fecha="2026-12-10T10:15:35" FormaPago="99" SubTotal="100.00" Moneda="MXN" Total="116.00" TipoDeComprobante="I" Exportacion="01" MetodoPago="PPD" LugarExpedicion="06002">
              {global}
              <cfdi:Emisor Rfc="H&amp;E951128469" Nombre="HERRERIA &amp; ELECTRICOS" RegimenFiscal="601"/>
              <cfdi:Receptor Rfc="URE180429TM6" Nombre="UNIVERSIDAD ROBOTICA ESPAÑOLA" DomicilioFiscalReceptor="86991" RegimenFiscalReceptor="601" UsoCFDI="G03"/>
              <cfdi:Conceptos>
                <cfdi:Concepto ClaveProdServ="81111500" NoIdentificacion="SERV01" Cantidad="1" ClaveUnidad="E48" Unidad="SERVICIO" Descripcion="Servicio de prueba" ValorUnitario="100.00" Importe="100.00" ObjetoImp="02">
                  <cfdi:Impuestos><cfdi:Traslados><cfdi:Traslado Base="100.00" Impuesto="002" TipoFactor="Tasa" TasaOCuota="0.160000" Importe="16.00"/></cfdi:Traslados></cfdi:Impuestos>
                </cfdi:Concepto>
              </cfdi:Conceptos>
            </cfdi:Comprobante>
            """;
    }

    private static string Nota(string uuidRelacionado) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <cfdi:Comprobante xmlns:cfdi="http://www.sat.gob.mx/cfd/4" Version="4.0" Folio="3" Fecha="2026-12-10T10:20:00" FormaPago="01" SubTotal="10.00" Moneda="MXN" Total="11.60" TipoDeComprobante="E" Exportacion="01" MetodoPago="PUE" LugarExpedicion="06002">
          <cfdi:CfdiRelacionados TipoRelacion="01"><cfdi:CfdiRelacionado UUID="{uuidRelacionado}"/></cfdi:CfdiRelacionados>
          <cfdi:Emisor Rfc="H&amp;E951128469" Nombre="HERRERIA &amp; ELECTRICOS" RegimenFiscal="601"/>
          <cfdi:Receptor Rfc="URE180429TM6" Nombre="UNIVERSIDAD ROBOTICA ESPAÑOLA" DomicilioFiscalReceptor="86991" RegimenFiscalReceptor="601" UsoCFDI="G02"/>
          <cfdi:Conceptos>
            <cfdi:Concepto ClaveProdServ="84111506" Cantidad="1" ClaveUnidad="ACT" Descripcion="Nota de Crédito" ValorUnitario="10.00" Importe="10.00" ObjetoImp="02">
              <cfdi:Impuestos><cfdi:Traslados><cfdi:Traslado Base="10.00" Impuesto="002" TipoFactor="Tasa" TasaOCuota="0.160000" Importe="1.60"/></cfdi:Traslados></cfdi:Impuestos>
            </cfdi:Concepto>
          </cfdi:Conceptos>
        </cfdi:Comprobante>
        """;

    private static string Pago(string uuidPagado) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <cfdi:Comprobante xmlns:cfdi="http://www.sat.gob.mx/cfd/4" xmlns:pago20="http://www.sat.gob.mx/Pagos20" Version="4.0" Folio="1" Fecha="2026-12-10T10:30:00" SubTotal="0" Moneda="XXX" Total="0" TipoDeComprobante="P" Exportacion="01" LugarExpedicion="06002">
          <cfdi:Emisor Rfc="H&amp;E951128469" Nombre="HERRERIA &amp; ELECTRICOS" RegimenFiscal="601"/>
          <cfdi:Receptor Rfc="URE180429TM6" Nombre="UNIVERSIDAD ROBOTICA ESPAÑOLA" DomicilioFiscalReceptor="86991" RegimenFiscalReceptor="601" UsoCFDI="CP01"/>
          <cfdi:Conceptos><cfdi:Concepto ClaveProdServ="84111506" Cantidad="1" ClaveUnidad="ACT" Descripcion="Pago" ValorUnitario="0" Importe="0" ObjetoImp="01"/></cfdi:Conceptos>
          <cfdi:Complemento>
            <pago20:Pagos Version="2.0">
              <pago20:Totales MontoTotalPagos="50.00"/>
              <pago20:Pago FechaPago="2026-12-10T12:00:00" FormaDePagoP="03" MonedaP="MXN" TipoCambioP="1" Monto="50.00">
                <pago20:DoctoRelacionado IdDocumento="{uuidPagado}" Folio="2" MonedaDR="MXN" EquivalenciaDR="1" NumParcialidad="1" ImpSaldoAnt="116.00" ImpPagado="50.00" ImpSaldoInsoluto="66.00" ObjetoImpDR="02">
                  <pago20:ImpuestosDR><pago20:TrasladosDR><pago20:TrasladoDR BaseDR="43.10" ImpuestoDR="002" TipoFactorDR="Tasa" TasaOCuotaDR="0.160000" ImporteDR="6.90"/></pago20:TrasladosDR></pago20:ImpuestosDR>
                </pago20:DoctoRelacionado>
              </pago20:Pago>
            </pago20:Pagos>
          </cfdi:Complemento>
        </cfdi:Comprobante>
        """;
}
