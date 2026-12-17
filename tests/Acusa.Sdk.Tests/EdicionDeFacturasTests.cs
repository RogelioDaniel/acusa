using System.Text.Json;
using Acusa.Contrato;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;
using Acusa.Sdk.Application.Simulado;
using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

/// <summary>Agregar, actualizar y eliminar movimientos; actualizar y eliminar facturas sin timbrar (servicio, gateway simulado y worker).</summary>
public sealed class EdicionDeFacturasTests
{
    private sealed record Escenario(DocumentoService Documentos, DocumentoGatewayEnMemoria Gateway, Ejecutor Ejecutor);

    private static async Task<Escenario> CrearEscenarioAsync(PoliticaEscritura? politica = null)
    {
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        var politicaUsada = politica ?? new PoliticaEscritura(true, true, true);
        var clientes = new ClienteGatewayEnMemoria();
        var productos = new ProductoGatewayEnMemoria();
        await clientes.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA CLIENTE"), default);
        await productos.CrearAsync(new NuevoProducto("PRUEBAPR1", "PRUEBA PRODUCTO", "PIEZA", 100m), default);
        await productos.CrearAsync(new NuevoProducto("PRUEBAPR2", "OTRO PRODUCTO", "PIEZA", 50m), default);
        var gateway = new DocumentoGatewayEnMemoria(clientes, productos);
        var documentos = new DocumentoService(gateway, sesion, politicaUsada);
        var ejecutor = new Ejecutor(new ClienteService(clientes, sesion, politicaUsada), new ProductoService(productos, sesion, politicaUsada), documentos);
        return new Escenario(documentos, gateway, ejecutor);
    }

    private static async Task<Documento> CrearFacturaAsync(Escenario escenario, string referencia = "EDICION 1")
    {
        var creada = await escenario.Documentos.CrearAsync(
            new NuevoDocumento("FAC", "A", "PRUEBACS12", referencia, [new NuevaPartida("PRUEBAPR1", 2, 100m, IvaPorcentaje: 16m)], FormaPago: "03"),
            default);
        Assert.Equal(TipoResultadoCrear.Creado, creada.Tipo);
        return creada.Documento!;
    }

    private static ReferenciaDocumento ReferenciaDe(Documento documento) =>
        new(null, documento.Concepto, documento.Serie, documento.Folio);

    private static async Task<IReadOnlyList<Movimiento>> MovimientosAsync(Escenario escenario, Documento documento)
    {
        var lectura = await escenario.Documentos.ListarMovimientosAsync(ReferenciaDe(documento), default);
        Assert.Equal(TipoResultadoDocumento.Hecho, lectura.Tipo);
        return lectura.Movimientos!;
    }

    private static async Task TimbrarAsync(Escenario escenario, Documento documento)
    {
        var emision = await escenario.Gateway.EmitirAsync(documento, "clave", default);
        Assert.Equal(TipoResultadoDocumento.Hecho, emision.Tipo);
    }

    private static TareaAsignada Tarea(string tipo, object datos) =>
        new("t1", tipo, "EMPRESA DE PRUEBA", JsonSerializer.SerializeToElement(datos));

    [Fact]
    public async Task Listar_movimientos_devuelve_los_de_la_factura_con_sus_importes()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var movimientos = await MovimientosAsync(escenario, factura);

        var movimiento = Assert.Single(movimientos);
        Assert.Equal("PRUEBAPR1", movimiento.ProductoCodigo);
        Assert.Equal(1, movimiento.Numero);
        Assert.Equal(200m, movimiento.Neto);
        Assert.Equal(16m, movimiento.IvaPorcentaje);
        Assert.Equal(32m, movimiento.Iva);
        Assert.Equal(232m, movimiento.Total);
    }

    [Fact]
    public async Task Listar_movimientos_es_una_consulta_y_no_pide_los_interruptores_de_escritura()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var soloLectura = new DocumentoService(escenario.Gateway, SesionLista(), new PoliticaEscritura(false));

        var lectura = await soloLectura.ListarMovimientosAsync(ReferenciaDe(factura), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, lectura.Tipo);
        Assert.Single(lectura.Movimientos!);
    }

    private static SesionSimulada SesionLista()
    {
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        return sesion;
    }

    [Fact]
    public async Task Agregar_movimiento_recalcula_los_totales_de_la_factura()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.AgregarMovimientoAsync(
            ReferenciaDe(factura), new NuevaPartida(" pruebapr2 ", 1, 50m, IvaPorcentaje: 16m, Observaciones: " Mes de diciembre "), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal(250m, resultado.Documento!.Neto);
        Assert.Equal(290m, resultado.Documento.Total);
        Assert.Equal(290m, resultado.Documento.Pendiente);
        Assert.Equal("PRUEBAPR2", resultado.Movimiento!.ProductoCodigo);
        Assert.Equal(58m, resultado.Movimiento.Total);
        Assert.Equal("Mes de diciembre", resultado.Movimiento.Observaciones);
        Assert.Equal(2, (await MovimientosAsync(escenario, factura)).Count);
    }

    [Theory]
    [InlineData(101, null, null, "El porcentaje de IVA del movimiento debe estar entre 0 y 100.")]
    [InlineData(null, -1, null, "El porcentaje de retención de IVA del movimiento debe estar entre 0 y 100.")]
    [InlineData(null, null, 120, "El porcentaje de IEPS del movimiento debe estar entre 0 y 100.")]
    public async Task Agregar_movimiento_con_porcentaje_fuera_de_rango_no_llega_a_la_factura(
        int? iva, int? retencionIva, int? ieps, string mensaje)
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.AgregarMovimientoAsync(
            ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, 50m, null, iva, retencionIva, ieps), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal(mensaje, resultado.Mensaje);
        Assert.Single(await MovimientosAsync(escenario, factura));
    }

    [Fact]
    public async Task Agregar_movimiento_sin_unidades_o_con_precio_negativo_es_invalido()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var sinUnidades = await escenario.Documentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 0, 50m), default);
        var precioNegativo = await escenario.Documentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, -1m), default);

        Assert.Equal("Las unidades del movimiento deben ser mayores que cero.", sinUnidades.Mensaje);
        Assert.Equal("El precio del movimiento no puede ser negativo.", precioNegativo.Mensaje);
    }

    [Fact]
    public async Task Agregar_movimiento_de_un_producto_que_no_existe_es_invalido()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("NOEXISTE", 1, 50m), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal("No existe el producto NOEXISTE.", resultado.Mensaje);
    }

    [Fact]
    public async Task Agregar_movimiento_a_una_factura_timbrada_se_rechaza_sin_tocarla()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        await TimbrarAsync(escenario, factura);

        var resultado = await escenario.Documentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, 50m), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal("La factura ya está timbrada; no se puede modificar.", resultado.Mensaje);
        Assert.Single(await MovimientosAsync(escenario, factura));
    }

    [Fact]
    public async Task Una_factura_cancelada_no_se_modifica()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        await escenario.Gateway.CancelarAsync(factura, null, null, null, default);

        var resultado = await escenario.Documentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, 50m), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal("La factura está cancelada; no se puede modificar.", resultado.Mensaje);
    }

    [Fact]
    public async Task Actualizar_movimiento_cambia_unidades_y_precio_y_recalcula_los_totales()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var movimiento = (await MovimientosAsync(escenario, factura))[0];

        var resultado = await escenario.Documentos.ActualizarMovimientoAsync(
            ReferenciaDe(factura), movimiento.Id, new CambiosMovimiento(Unidades: 3, Precio: 80m), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal(3m, resultado.Movimiento!.Unidades);
        Assert.Equal(240m, resultado.Movimiento.Neto);
        Assert.Equal(16m, resultado.Movimiento.IvaPorcentaje);
        Assert.Equal(240m, resultado.Documento!.Neto);
        Assert.Equal(278.40m, resultado.Documento.Total);
    }

    [Fact]
    public async Task Actualizar_movimiento_cambia_impuestos_y_observaciones()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var movimiento = (await MovimientosAsync(escenario, factura))[0];

        var resultado = await escenario.Documentos.ActualizarMovimientoAsync(
            ReferenciaDe(factura), movimiento.Id, new CambiosMovimiento(IvaPorcentaje: 0m, Observaciones: "  Sin IVA  "), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal(0m, resultado.Movimiento!.IvaPorcentaje);
        Assert.Equal("Sin IVA", resultado.Movimiento.Observaciones);
        Assert.Equal(200m, resultado.Documento!.Total);
    }

    [Fact]
    public async Task Actualizar_movimiento_sin_cambios_o_con_unidades_en_cero_es_invalido()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var movimiento = (await MovimientosAsync(escenario, factura))[0];

        var sinCambios = await escenario.Documentos.ActualizarMovimientoAsync(ReferenciaDe(factura), movimiento.Id, new CambiosMovimiento(), default);
        var unidadesEnCero = await escenario.Documentos.ActualizarMovimientoAsync(ReferenciaDe(factura), movimiento.Id, new CambiosMovimiento(Unidades: 0), default);
        var porcentajeFueraDeRango = await escenario.Documentos.ActualizarMovimientoAsync(
            ReferenciaDe(factura), movimiento.Id, new CambiosMovimiento(IepsPorcentaje: 101), default);

        Assert.StartsWith("No hay nada que cambiar", sinCambios.Mensaje);
        Assert.Equal("Las unidades del movimiento deben ser mayores que cero.", unidadesEnCero.Mensaje);
        Assert.Equal("El porcentaje de IEPS del movimiento debe estar entre 0 y 100.", porcentajeFueraDeRango.Mensaje);
    }

    [Fact]
    public async Task Actualizar_un_movimiento_de_otra_factura_responde_que_no_existe()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var otraFactura = await CrearFacturaAsync(escenario, "EDICION 2");
        var movimientoAjeno = (await MovimientosAsync(escenario, otraFactura))[0];

        var resultado = await escenario.Documentos.ActualizarMovimientoAsync(
            ReferenciaDe(factura), movimientoAjeno.Id, new CambiosMovimiento(Unidades: 5), default);

        Assert.Equal(TipoResultadoDocumento.NoEncontrado, resultado.Tipo);
        Assert.Equal($"La factura FAC A {factura.Folio} no tiene el movimiento {movimientoAjeno.Id}.", resultado.Mensaje);
        Assert.Equal(2m, (await MovimientosAsync(escenario, otraFactura))[0].Unidades);
    }

    [Fact]
    public async Task Eliminar_movimiento_recalcula_los_totales()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var original = (await MovimientosAsync(escenario, factura))[0];
        await escenario.Documentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, 50m, IvaPorcentaje: 16m), default);

        var resultado = await escenario.Documentos.EliminarMovimientoAsync(ReferenciaDe(factura), original.Id, default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal(50m, resultado.Documento!.Neto);
        Assert.Equal(58m, resultado.Documento.Total);
        var restante = Assert.Single(await MovimientosAsync(escenario, factura));
        Assert.Equal("PRUEBAPR2", restante.ProductoCodigo);
    }

    [Fact]
    public async Task Eliminar_movimiento_con_id_invalido_no_llega_a_la_factura()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.EliminarMovimientoAsync(ReferenciaDe(factura), 0, default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal("El movimientoId debe ser mayor que cero.", resultado.Mensaje);
        Assert.Single(await MovimientosAsync(escenario, factura));
    }

    [Fact]
    public async Task Actualizar_factura_cambia_referencia_fecha_y_pago()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.ActualizarAsync(
            ReferenciaDe(factura),
            new CambiosDocumento(" nueva ref ", new DateOnly(2026, 12, 1), "99", "ppd", "Entrega parcial"),
            default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal("NUEVA REF", resultado.Documento!.Referencia);
        Assert.StartsWith("12/01/2026", resultado.Documento.Fecha);
        Assert.Equal("99", resultado.Documento.FormaPago);
        Assert.Equal(MetodosPago.Parcialidades, resultado.Documento.MetodoPago);
        Assert.Equal("Entrega parcial", resultado.Documento.Observaciones);
        Assert.Equal(232m, resultado.Documento.Total);
    }

    [Theory]
    [InlineData("REFERENCIA MAS LARGA QUE VEINTE", null, null, "La referencia admite hasta 20 caracteres.")]
    [InlineData(null, "3", null, "La forma de pago es la clave SAT de dos dígitos, por ejemplo 01 o 99.")]
    [InlineData(null, null, "PPX", "El método de pago es PUE o PPD.")]
    public async Task Actualizar_factura_con_datos_invalidos_no_la_toca(string? referencia, string? formaPago, string? metodoPago, string mensaje)
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.ActualizarAsync(ReferenciaDe(factura), new CambiosDocumento(referencia, null, formaPago, metodoPago), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal(mensaje, resultado.Mensaje);
        Assert.Equal("EDICION 1", (await escenario.Documentos.ObtenerAsync("FAC", "A", factura.Folio, default))!.Referencia);
    }

    [Fact]
    public async Task Actualizar_factura_timbrada_se_rechaza()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        await TimbrarAsync(escenario, factura);

        var resultado = await escenario.Documentos.ActualizarAsync(ReferenciaDe(factura), new CambiosDocumento(Referencia: "OTRA"), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal("La factura ya está timbrada; no se puede modificar.", resultado.Mensaje);
    }

    [Fact]
    public async Task Eliminar_factura_sin_timbrar_la_borra()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var resultado = await escenario.Documentos.EliminarAsync(ReferenciaDe(factura), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal(factura.Folio, resultado.Documento!.Folio);
        Assert.Null(await escenario.Documentos.ObtenerAsync("FAC", "A", factura.Folio, default));
        var otraVez = await escenario.Documentos.EliminarAsync(ReferenciaDe(factura), default);
        Assert.Equal(TipoResultadoDocumento.NoEncontrado, otraVez.Tipo);
    }

    [Fact]
    public async Task Eliminar_factura_timbrada_pide_cancelarla()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        await TimbrarAsync(escenario, factura);

        var resultado = await escenario.Documentos.EliminarAsync(ReferenciaDe(factura), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Equal("La factura ya está timbrada; no se puede eliminar; cancélela.", resultado.Mensaje);
        Assert.NotNull(await escenario.Documentos.ObtenerAsync("FAC", "A", factura.Folio, default));
    }

    [Fact]
    public async Task Sin_el_interruptor_de_documentos_no_se_edita_ni_se_elimina()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var sinDocumentos = new DocumentoService(escenario.Gateway, SesionLista(), new PoliticaEscritura(true, false));

        var eliminacion = await sinDocumentos.EliminarAsync(ReferenciaDe(factura), default);
        var agregado = await sinDocumentos.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, 50m), default);

        Assert.Equal("Los documentos están deshabilitados. Se activa con Contpaqi:PermitirDocumentos.", eliminacion.Mensaje);
        Assert.Equal(eliminacion.Mensaje, agregado.Mensaje);
        Assert.NotNull(await escenario.Documentos.ObtenerAsync("FAC", "A", factura.Folio, default));
    }

    [Fact]
    public async Task Editar_una_factura_sin_timbrar_no_pide_el_interruptor_de_timbrado()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var sinTimbrado = new DocumentoService(escenario.Gateway, SesionLista(), new PoliticaEscritura(true, true, false));

        var resultado = await sinTimbrado.AgregarMovimientoAsync(ReferenciaDe(factura), new NuevaPartida("PRUEBAPR2", 1, 50m), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
    }

    [Fact]
    public async Task Editar_una_factura_que_no_existe_responde_no_encontrado()
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Documentos.EliminarAsync(new ReferenciaDocumento(null, "FAC", "A", 99), default);

        Assert.Equal(TipoResultadoDocumento.NoEncontrado, resultado.Tipo);
        Assert.Equal("No existe el documento FAC A 99.", resultado.Mensaje);
    }

    [Fact]
    public async Task Crear_conserva_los_mensajes_de_cada_partida()
    {
        var escenario = await CrearEscenarioAsync();

        var resultado = await escenario.Documentos.CrearAsync(
            new NuevoDocumento("FAC", "A", "PRUEBACS12", "EDICION", [new NuevaPartida("PRUEBAPR1", 1, 10m), new NuevaPartida("PRUEBAPR1", 1, 10m, IvaPorcentaje: 101m)]),
            default);

        Assert.Equal(TipoResultadoCrear.Invalido, resultado.Tipo);
        Assert.Equal("El porcentaje de IVA de la partida 2 debe estar entre 0 y 100.", resultado.Mensaje);
    }

    [Fact]
    public async Task El_worker_ejecuta_las_seis_operaciones_de_edicion()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var documento = new { concepto = "FAC", serie = "A", folio = factura.Folio };

        var lectura = await escenario.Ejecutor.EjecutarAsync(Tarea(Operaciones.MovimientosLeer, documento), default);
        var idOriginal = lectura.Datos!.Value.GetProperty("movimientos")[0].GetProperty("id").GetInt32();
        var agregado = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.MovimientoAgregar, new { documento.concepto, documento.serie, documento.folio, movimiento = new { productoCodigo = "PRUEBAPR2", unidades = 2, precio = 50, ivaPorcentaje = 16 } }),
            default);
        var idAgregado = agregado.Datos!.Value.GetProperty("movimiento").GetProperty("id").GetInt32();
        var actualizado = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.MovimientoActualizar, new { documento.concepto, documento.serie, documento.folio, movimientoId = idAgregado, unidades = 1 }),
            default);
        var eliminado = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.MovimientoEliminar, new { documento.concepto, documento.serie, documento.folio, movimientoId = idOriginal }),
            default);
        var facturaActualizada = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.DocumentoActualizar, new { documento.concepto, documento.serie, documento.folio, referencia = "CAMBIADA", fecha = "2026-12-02" }),
            default);
        var facturaEliminada = await escenario.Ejecutor.EjecutarAsync(Tarea(Operaciones.DocumentoEliminar, documento), default);

        Assert.True(lectura.Exito);
        Assert.True(agregado.Exito, agregado.Error);
        Assert.Equal(348m, agregado.Datos.Value.GetProperty("documento").GetProperty("total").GetDecimal());
        Assert.True(actualizado.Exito, actualizado.Error);
        Assert.Equal(1m, actualizado.Datos!.Value.GetProperty("movimiento").GetProperty("unidades").GetDecimal());
        Assert.True(eliminado.Exito, eliminado.Error);
        Assert.Equal(58m, eliminado.Datos!.Value.GetProperty("documento").GetProperty("total").GetDecimal());
        Assert.Equal(idOriginal, eliminado.Datos.Value.GetProperty("movimientoEliminado").GetInt32());
        Assert.True(facturaActualizada.Exito, facturaActualizada.Error);
        Assert.Equal("CAMBIADA", facturaActualizada.Datos!.Value.GetProperty("documento").GetProperty("referencia").GetString());
        Assert.True(facturaEliminada.Exito, facturaEliminada.Error);
        Assert.True(facturaEliminada.Datos!.Value.GetProperty("eliminado").GetBoolean());
        Assert.Null(await escenario.Documentos.ObtenerAsync("FAC", "A", factura.Folio, default));
    }

    [Fact]
    public async Task El_worker_no_cambia_el_producto_de_un_movimiento()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        var movimiento = (await MovimientosAsync(escenario, factura))[0];

        var resultado = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.MovimientoActualizar, new { concepto = "FAC", serie = "A", folio = factura.Folio, movimientoId = movimiento.Id, productoCodigo = "PRUEBAPR2" }),
            default);

        Assert.False(resultado.Exito);
        Assert.Equal("Para cambiar el producto, elimine el movimiento y agregue otro.", resultado.Error);
        Assert.Equal("PRUEBAPR1", (await MovimientosAsync(escenario, factura))[0].ProductoCodigo);
    }

    [Fact]
    public async Task El_worker_pide_el_movimiento_al_agregar_y_una_fecha_valida_al_actualizar()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);

        var sinMovimiento = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.MovimientoAgregar, new { concepto = "FAC", serie = "A", folio = factura.Folio }), default);
        var fechaInvalida = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.DocumentoActualizar, new { concepto = "FAC", serie = "A", folio = factura.Folio, fecha = "01/12/2026" }), default);

        Assert.False(sinMovimiento.Exito);
        Assert.Equal("Indique 'movimiento' con productoCodigo, unidades y precio.", sinMovimiento.Error);
        Assert.False(fechaInvalida.Exito);
        Assert.Equal("La fecha debe venir como año-mes-día, por ejemplo 2026-11-09.", fechaInvalida.Error);
    }

    [Fact]
    public async Task El_worker_responde_el_rechazo_de_una_factura_timbrada()
    {
        var escenario = await CrearEscenarioAsync();
        var factura = await CrearFacturaAsync(escenario);
        await TimbrarAsync(escenario, factura);

        var resultado = await escenario.Ejecutor.EjecutarAsync(
            Tarea(Operaciones.DocumentoEliminar, new { concepto = "FAC", serie = "A", folio = factura.Folio }), default);

        Assert.False(resultado.Exito);
        Assert.Equal("La factura ya está timbrada; no se puede eliminar; cancélela.", resultado.Error);
    }

    [Fact]
    public void Las_operaciones_de_edicion_las_implementa_el_worker_y_solo_la_consulta_se_reintenta()
    {
        string[] escrituras = [Operaciones.MovimientoAgregar, Operaciones.MovimientoActualizar, Operaciones.MovimientoEliminar, Operaciones.DocumentoActualizar, Operaciones.DocumentoEliminar];

        Assert.Contains(Operaciones.MovimientosLeer, Operaciones.ImplementadasPorElWorker);
        Assert.True(Operaciones.EsLectura(Operaciones.MovimientosLeer));
        foreach (var operacion in escrituras)
        {
            Assert.Contains(operacion, Operaciones.ImplementadasPorElWorker);
            Assert.DoesNotContain(operacion, Operaciones.Soportadas);
            Assert.False(Operaciones.EsLectura(operacion));
        }
    }
}
