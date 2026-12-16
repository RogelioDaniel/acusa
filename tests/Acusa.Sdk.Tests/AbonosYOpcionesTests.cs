using System.Text.Json;
using Acusa.Contrato;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;
using Acusa.Sdk.Application.Simulado;
using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

public sealed class AbonosYOpcionesTests
{
    private const string CodigoCliente = "CLI1";
    private const string CodigoProducto = "PR1";
    private const string ConceptoFactura = "5";
    private const string ConceptoPago = "10";
    private const string UuidCualquiera = "AAAAAAAA-0000-4000-8000-000000000001";

    private sealed class ClaveFija : IProveedorClaveCertificado
    {
        public string? ObtenerClave(string empresa) => "clave-de-prueba";
    }

    private sealed record Escenario(DocumentoService Servicio, DocumentoGatewayEnMemoria Gateway, Ejecutor Ejecutor);

    private static async Task<Escenario> CrearEscenarioAsync()
    {
        var clientes = new ClienteGatewayEnMemoria();
        var productos = new ProductoGatewayEnMemoria();
        await clientes.CrearAsync(new NuevoCliente(CodigoCliente, "CLIENTE UNO"), default);
        await clientes.CrearAsync(new NuevoCliente("CLI2", "CLIENTE DOS"), default);
        await productos.CrearAsync(new NuevoProducto(CodigoProducto, "PRODUCTO", "PIEZA", 100m), default);
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        var gateway = new DocumentoGatewayEnMemoria(clientes, productos);
        var servicio = new DocumentoService(gateway, sesion, new PoliticaEscritura(true, true, true), new ClaveFija());
        return new Escenario(servicio, gateway, new Ejecutor(null!, null!, servicio));
    }

    private static NuevoDocumento Factura() =>
        new(ConceptoFactura, null, CodigoCliente, string.Empty, [new NuevaPartida(CodigoProducto, 1, 100m)]);

    private static async Task<Documento> TimbrarFacturaAsync(Escenario escenario, NuevoDocumento? factura = null)
    {
        var creada = await escenario.Servicio.CrearAsync(factura ?? Factura(), default);
        var timbrada = await escenario.Servicio.EmitirAsync(new ReferenciaDocumento(creada.Documento!.Id, ConceptoFactura, null, 0), default);
        return timbrada.Documento!;
    }

    private static NuevoAbono Pago(Documento factura, decimal importe) =>
        new(ConceptoPago, null, CodigoCliente, string.Empty, importe, [new FacturaAbonada(factura.Concepto, factura.Serie, factura.Folio, importe)]);

    [Fact]
    public async Task Crear_EnOtraMoneda_GuardaMonedaYTipoDeCambio()
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Servicio.CrearAsync(Factura() with { IdMoneda = 2, TipoCambio = 18.5m }, default);

        Assert.Equal(2, resultado.Documento!.IdMoneda);
        Assert.Equal(18.5m, resultado.Documento.TipoCambio);
    }

    [Theory]
    [InlineData(1, 18.5)]
    [InlineData(0, 1)]
    [InlineData(2, 0)]
    public async Task Crear_MonedaOTipoDeCambioInvalido_LoRechaza(int idMoneda, double tipoCambio)
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Servicio.CrearAsync(Factura() with { IdMoneda = idMoneda, TipoCambio = (decimal)tipoCambio }, default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
    }

    [Fact]
    public async Task Crear_MetodoDePagoDesconocido_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Servicio.CrearAsync(Factura() with { MetodoPago = "XYZ" }, default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
    }

    [Fact]
    public async Task Crear_ConRelacion_LaGuardaConElDocumento()
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Servicio.CrearAsync(
            Factura() with { Relacion = new RelacionCfdi(TiposRelacion.Sustitucion, [UuidCualquiera.ToLowerInvariant()]) }, default);

        var relacion = escenario.Gateway.Relaciones[resultado.Documento!.Id];
        Assert.Equal(TiposRelacion.Sustitucion, relacion.Tipo);
        Assert.Equal([UuidCualquiera], relacion.Uuids);
    }

    [Fact]
    public async Task Crear_RelacionSinUuid_LaRechaza()
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Servicio.CrearAsync(Factura() with { Relacion = new RelacionCfdi(TiposRelacion.Sustitucion, []) }, default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
    }

    [Fact]
    public async Task CrearAbono_PagoParcial_BajaElSaldoDeLaFactura()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 16m), default);

        var saldo = (await escenario.Servicio.ObtenerPorIdAsync(factura.Id, default))!.Pendiente;
        Assert.Equal(TipoResultadoCrear.Creado, resultado.Tipo);
        Assert.Equal(100m, saldo);
    }

    [Fact]
    public async Task CrearAbono_VariasFacturas_BajaElSaldoDeCadaUna()
    {
        var escenario = await CrearEscenarioAsync();
        var primera = await TimbrarFacturaAsync(escenario);
        var segunda = await TimbrarFacturaAsync(escenario);
        var pago = Pago(primera, 116m) with
        {
            Importe = 166m,
            Facturas = [new FacturaAbonada(primera.Concepto, null, primera.Folio, 116m), new FacturaAbonada(segunda.Concepto, null, segunda.Folio, 50m)],
        };

        await escenario.Servicio.CrearAbonoAsync(pago, default);

        Assert.Equal(0m, (await escenario.Servicio.ObtenerPorIdAsync(primera.Id, default))!.Pendiente);
        Assert.Equal(66m, (await escenario.Servicio.ObtenerPorIdAsync(segunda.Id, default))!.Pendiente);
    }

    [Fact]
    public async Task CrearAbono_ImporteMayorQueElSaldo_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 116.01m), default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
        Assert.Contains("saldo pendiente", resultado.Mensaje);
    }

    [Fact]
    public async Task CrearAbono_FacturaSinTimbrar_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var borrador = (await escenario.Servicio.CrearAsync(Factura(), default)).Documento!;

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(borrador, 10m), default);

        Assert.Contains("no está timbrada", resultado.Mensaje);
    }

    [Fact]
    public async Task CrearAbono_FacturaDeOtroCliente_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 10m) with { ClienteCodigo = "CLI2" }, default);

        Assert.Contains("es del cliente", resultado.Mensaje);
    }

    [Fact]
    public async Task CrearAbono_FacturaEnOtraMoneda_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario, Factura() with { IdMoneda = 2, TipoCambio = 18.5m });

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 10m), default);

        Assert.Contains("deben ser la misma", resultado.Mensaje);
    }

    [Fact]
    public async Task CrearAbono_FacturaInexistente_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura with { Folio = 999 }, 10m), default);

        Assert.Contains("No existe la factura", resultado.Mensaje);
    }

    [Fact]
    public async Task CrearAbono_FacturaCancelada_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);
        await escenario.Servicio.CancelarAsync(new ReferenciaDocumento(factura.Id, ConceptoFactura, null, 0), "02", null, default);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 10m), default);

        Assert.Contains("está cancelada", resultado.Mensaje);
    }

    [Fact]
    public async Task CrearAbono_NotaDeCredito_QuedaRelacionadaConElUuidDeLaFactura()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 10m) with { Concepto = "8", TipoRelacion = TiposRelacion.NotaCredito }, default);

        var relacion = escenario.Gateway.Relaciones[resultado.Documento!.Id];
        Assert.Equal(TiposRelacion.NotaCredito, relacion.Tipo);
        Assert.Equal([factura.Uuid!], relacion.Uuids);
    }

    [Fact]
    public async Task CrearAbono_TipoDeRelacionInvalido_LoRechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);

        var resultado = await escenario.Servicio.CrearAbonoAsync(Pago(factura, 10m) with { TipoRelacion = "09" }, default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
    }

    [Fact]
    public async Task CrearAbono_DocumentosDeshabilitados_LoRechaza()
    {
        var politica = new PoliticaEscritura(true, false, false);

        var motivo = politica.Validar(new NuevoAbono(ConceptoPago, null, CodigoCliente, string.Empty, 10m, [new FacturaAbonada(ConceptoFactura, null, 1, 10m)]));

        Assert.Contains("deshabilitados", motivo);
    }

    [Fact]
    public async Task Cancelar_Pago_RegresaElSaldoALaFactura()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);
        var pago = (await escenario.Servicio.CrearAbonoAsync(Pago(factura, 16m), default)).Documento!;

        await escenario.Servicio.CancelarAsync(new ReferenciaDocumento(pago.Id, ConceptoPago, null, 0), null, null, default);

        Assert.Equal(116m, (await escenario.Servicio.ObtenerPorIdAsync(factura.Id, default))!.Pendiente);
    }

    [Fact]
    public async Task Ejecutar_DocumentoConOpciones_LeeMonedaMetodoYRelacion()
    {
        var escenario = await CrearEscenarioAsync();
        var datos = JsonSerializer.SerializeToElement(new
        {
            concepto = ConceptoFactura,
            clienteCodigo = CodigoCliente,
            formaPago = "99",
            idMoneda = 2,
            tipoCambio = 18.5m,
            metodoPago = "PPD",
            relacion = new { tipo = "04", uuids = new[] { UuidCualquiera } },
            partidas = new[] { new { productoCodigo = CodigoProducto, unidades = 1, precio = 100 } },
        });

        var resultado = await escenario.Ejecutor.EjecutarAsync(new TareaAsignada("1", Operaciones.DocumentoCrearConOpciones, "EMPRESA", datos), default);

        var documento = (await escenario.Servicio.ObtenerPorIdAsync(1, default))!;
        Assert.True(resultado.Exito, resultado.Error);
        Assert.Equal((2, 18.5m, "PPD"), (documento.IdMoneda, documento.TipoCambio, documento.MetodoPago));
        Assert.Equal("04", escenario.Gateway.Relaciones[1].Tipo);
    }

    [Fact]
    public async Task Ejecutar_AbonoCrear_DevuelveElAbonoConSuFolio()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await TimbrarFacturaAsync(escenario);
        var datos = JsonSerializer.SerializeToElement(new
        {
            concepto = ConceptoPago,
            clienteCodigo = CodigoCliente,
            fecha = "2026-12-02",
            formaPago = "03",
            importe = 16m,
            facturas = new[] { new { concepto = factura.Concepto, serie = factura.Serie, folio = factura.Folio, importe = 16m } },
        });

        var resultado = await escenario.Ejecutor.EjecutarAsync(new TareaAsignada("1", Operaciones.AbonoCrear, "EMPRESA", datos), default);

        Assert.True(resultado.Exito, resultado.Error);
        Assert.Equal(1, resultado.Datos!.Value.GetProperty("folio").GetInt64());
    }

    [Fact]
    public async Task Ejecutar_AbonoConFechaMalEscrita_Falla()
    {
        var escenario = await CrearEscenarioAsync();
        var datos = JsonSerializer.SerializeToElement(new { concepto = ConceptoPago, clienteCodigo = CodigoCliente, fecha = "02/12/2026" });

        var resultado = await escenario.Ejecutor.EjecutarAsync(new TareaAsignada("1", Operaciones.AbonoCrear, "EMPRESA", datos), default);

        Assert.False(resultado.Exito);
        Assert.Contains("año-mes-día", resultado.Error);
    }
}
