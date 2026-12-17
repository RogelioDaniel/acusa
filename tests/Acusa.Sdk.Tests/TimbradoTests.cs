using System.Text.Json;
using Acusa.Contrato;
using Acusa.Sdk.Application;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Application.Productos;
using Acusa.Sdk.Application.Simulado;
using Acusa.Sdk.Worker;

namespace Acusa.Sdk.Tests;

public class TimbradoTests
{
    private const string Uuid = "0C8E2F3A-7B1D-4E55-9A60-3F2B1C4D5E6F";

    private sealed class ClaveFija(string? clave) : IProveedorClaveCertificado
    {
        public string? ObtenerClave(string empresa) => clave;
    }

    private sealed class ClavePorEmpresa(Dictionary<string, string> claves) : IProveedorClaveCertificado
    {
        public string? ObtenerClave(string empresa) => claves.GetValueOrDefault(empresa);
    }

    /// <summary>Gateway que registra lo que recibe, para comprobar qué pasa (y qué no) hasta el SDK.</summary>
    private sealed class GatewayEspia(IDocumentoGateway interno) : IDocumentoGateway
    {
        public List<string> Llamadas { get; } = [];
        public string? ClaveRecibida { get; private set; }
        public string? MotivoRecibido { get; private set; }
        public string? ClaveAlCancelar { get; private set; }
        public ResultadoDocumento? RechazoAlCancelar { get; set; }
        public ResultadoDocumento? RechazoAlEmitir { get; set; }

        public Task<Documento?> BuscarAsync(string concepto, string serie, long folio, CancellationToken ct) => interno.BuscarAsync(concepto, serie, folio, ct);
        public Task<Documento?> BuscarPorIdAsync(int id, CancellationToken ct) => interno.BuscarPorIdAsync(id, ct);
        public Task<ResultadoCrearDocumento> CrearAsync(NuevoDocumento documento, CancellationToken ct) => interno.CrearAsync(documento, ct);

        public Task<ResultadoCrearDocumento> CrearAbonoAsync(NuevoAbono abono, CancellationToken ct) => interno.CrearAbonoAsync(abono, ct);

        public Task<ResultadoDocumento> EmitirAsync(Documento documento, string claveCertificado, CancellationToken ct)
        {
            Llamadas.Add("emitir");
            ClaveRecibida = claveCertificado;
            if (RechazoAlEmitir is not null)
            {
                return Task.FromResult(RechazoAlEmitir);
            }

            return interno.EmitirAsync(documento, claveCertificado, ct);
        }

        public Task<ResultadoArchivos> EntregarArchivosAsync(Documento documento, FormatoArchivo formato, bool incluirContenido, CancellationToken ct)
        {
            Llamadas.Add("entregar");
            return interno.EntregarArchivosAsync(documento, formato, incluirContenido, ct);
        }

        public Task<ResultadoDocumento> CancelarAsync(Documento documento, string? motivo, string? uuidSustituto, string? claveCertificado, CancellationToken ct)
        {
            Llamadas.Add("cancelar");
            MotivoRecibido = motivo;
            ClaveAlCancelar = claveCertificado;
            if (RechazoAlCancelar is not null)
            {
                return Task.FromResult(RechazoAlCancelar);
            }

            return interno.CancelarAsync(documento, motivo, uuidSustituto, claveCertificado, ct);
        }

        public Task<IReadOnlyList<Movimiento>> ListarMovimientosAsync(Documento documento, CancellationToken ct) =>
            interno.ListarMovimientosAsync(documento, ct);

        public Task<ResultadoEdicion> AgregarMovimientoAsync(Documento documento, NuevaPartida movimiento, CancellationToken ct)
        {
            Llamadas.Add("agregar movimiento");
            return interno.AgregarMovimientoAsync(documento, movimiento, ct);
        }

        public Task<ResultadoEdicion> ActualizarMovimientoAsync(Documento documento, int idMovimiento, CambiosMovimiento cambios, CancellationToken ct)
        {
            Llamadas.Add("actualizar movimiento");
            return interno.ActualizarMovimientoAsync(documento, idMovimiento, cambios, ct);
        }

        public Task<ResultadoEdicion> EliminarMovimientoAsync(Documento documento, int idMovimiento, CancellationToken ct)
        {
            Llamadas.Add("eliminar movimiento");
            return interno.EliminarMovimientoAsync(documento, idMovimiento, ct);
        }

        public Task<ResultadoEdicion> ActualizarAsync(Documento documento, CambiosDocumento cambios, CancellationToken ct)
        {
            Llamadas.Add("actualizar");
            return interno.ActualizarAsync(documento, cambios, ct);
        }

        public Task<ResultadoEdicion> EliminarAsync(Documento documento, CancellationToken ct)
        {
            Llamadas.Add("eliminar");
            return interno.EliminarAsync(documento, ct);
        }
    }

    private sealed class Escenario
    {
        public required DocumentoService Servicio { get; init; }
        public required GatewayEspia Gateway { get; init; }
        public required DocumentoGatewayEnMemoria Memoria { get; init; }
        public required SesionSimulada Sesion { get; init; }
    }

    private static async Task<Escenario> CrearAsync(bool escritura = true, bool documentos = true, bool timbrado = true, string? clave = "secreto", IProveedorClaveCertificado? claves = null)
    {
        var clientes = new ClienteGatewayEnMemoria();
        var productos = new ProductoGatewayEnMemoria();
        await clientes.CrearAsync(new NuevoCliente("PRUEBACS12", "PRUEBA CLIENTE"), default);
        await productos.CrearAsync(new NuevoProducto("PRUEBAPR1", "PRUEBA PRODUCTO", "PIEZA", 100m), default);
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();

        var memoria = new DocumentoGatewayEnMemoria(clientes, productos);
        var espia = new GatewayEspia(memoria);
        return new Escenario
        {
            Memoria = memoria,
            Gateway = espia,
            Sesion = sesion,
            Servicio = new DocumentoService(espia, sesion, new PoliticaEscritura(escritura, documentos, timbrado), claves ?? new ClaveFija(clave)),
        };
    }

    private static async Task<Documento> NuevoDocumentoAsync(Escenario e, string referencia = "PRUEBA DOC 1")
    {
        var r = await e.Memoria.CrearAsync(new NuevoDocumento("FAC", "A", "PRUEBACS12", referencia, [new NuevaPartida("PRUEBAPR1", 1, 100m)]), default);
        return r.Documento!;
    }

    private static ReferenciaDocumento Ref(Documento d) => new(null, d.Concepto, d.Serie, d.Folio);

    [Fact]
    public async Task Timbrar_asigna_uuid_y_pasa_la_clave_del_worker_al_gateway()
    {
        var e = await CrearAsync(clave: "mi-clave");
        var d = await NuevoDocumentoAsync(e);

        var r = await e.Servicio.EmitirAsync(Ref(d), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, r.Tipo);
        Assert.False(string.IsNullOrWhiteSpace(r.Documento!.Uuid));
        Assert.Equal("mi-clave", e.Gateway.ClaveRecibida);
        Assert.Equal(r.Documento.Uuid, (await e.Memoria.BuscarAsync("FAC", "A", d.Folio, default))!.Uuid);
    }

    [Theory]
    [InlineData("adEMPRESA_A", "clave-a")]
    [InlineData("adEMPRESA_B", "clave-b")]
    public async Task EmitirAsync_WorkerConVariasEmpresas_UsaLaClaveDeLaEmpresaAbierta(string empresa, string claveEsperada)
    {
        var claves = new ClavePorEmpresa(new() { ["adEMPRESA_A"] = "clave-a", ["adEMPRESA_B"] = "clave-b" });
        var escenario = await CrearAsync(claves: claves);
        var documento = await NuevoDocumentoAsync(escenario);
        await escenario.Sesion.CambiarEmpresaAsync($@"C:\Compac\Empresas\{empresa}\");

        var resultado = await escenario.Servicio.EmitirAsync(Ref(documento), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, resultado.Tipo);
        Assert.Equal(claveEsperada, escenario.Gateway.ClaveRecibida);
    }

    [Fact]
    public async Task EmitirAsync_EmpresaSinClave_NombraLaEmpresaYNoTimbra()
    {
        var escenario = await CrearAsync(claves: new ClavePorEmpresa(new() { ["adEMPRESA_A"] = "clave-a" }));
        var documento = await NuevoDocumentoAsync(escenario);
        await escenario.Sesion.CambiarEmpresaAsync(@"C:\Compac\Empresas\adEMPRESA_B");

        var resultado = await escenario.Servicio.EmitirAsync(Ref(documento), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, resultado.Tipo);
        Assert.Contains("contraseña del certificado de adEMPRESA_B", resultado.Mensaje!);
        Assert.Empty(escenario.Gateway.Llamadas);
    }

    [Fact]
    public async Task EmitirAsync_CertificadoRechazado_DiceQueContrasenaRevisar()
    {
        var escenario = await CrearAsync(clave: "equivocada");
        var documento = await NuevoDocumentoAsync(escenario);
        await escenario.Sesion.CambiarEmpresaAsync(@"C:\Compac\Empresas\adEMPRESA_B");
        escenario.Gateway.RechazoAlEmitir = new ResultadoDocumento(
            TipoResultadoDocumento.ErrorSdk,
            Mensaje: "fEmitirDocumento = 160401: Certificado - Error al validar el certificado",
            CodigoSdk: 160401);

        var resultado = await escenario.Servicio.EmitirAsync(Ref(documento), default);

        Assert.Equal(160401, resultado.CodigoSdk);
        Assert.StartsWith("fEmitirDocumento = 160401: Certificado - Error al validar el certificado.", resultado.Mensaje);
        Assert.Contains("contraseña del certificado de adEMPRESA_B", resultado.Mensaje!);
        Assert.DoesNotContain("equivocada", resultado.Mensaje!);
    }

    [Fact]
    public async Task EmitirAsync_OtroErrorDelSdk_ConservaElMensaje()
    {
        var escenario = await CrearAsync();
        var documento = await NuevoDocumentoAsync(escenario);
        var rechazo = new ResultadoDocumento(TipoResultadoDocumento.ErrorSdk, Mensaje: "fEmitirDocumento = 160423: otro", CodigoSdk: 160423);
        escenario.Gateway.RechazoAlEmitir = rechazo;

        Assert.Equal(rechazo, await escenario.Servicio.EmitirAsync(Ref(documento), default));
    }

    [Fact]
    public async Task Timbrar_por_documentoId_funciona_igual_que_por_concepto_serie_y_folio()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);

        var r = await e.Servicio.EmitirAsync(new ReferenciaDocumento(d.Id, string.Empty, null, 0), default);

        Assert.Equal(TipoResultadoDocumento.Hecho, r.Tipo);
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Con_un_candado_cerrado_no_se_llega_al_gateway(bool escritura, bool documentos, bool timbrado)
    {
        var e = await CrearAsync(escritura, documentos, timbrado);
        var d = await NuevoDocumentoAsync(e);

        var timbra = await e.Servicio.EmitirAsync(Ref(d), default);
        var cancela = await e.Servicio.CancelarAsync(Ref(d), "02", null, default);

        Assert.Equal(TipoResultadoDocumento.Invalido, timbra.Tipo);
        Assert.Equal(TipoResultadoDocumento.Invalido, cancela.Tipo);
        Assert.Empty(e.Gateway.Llamadas);
    }

    [Fact]
    public async Task Al_cancelar_una_factura_timbrada_se_entrega_la_contrasena_del_certificado_de_la_empresa()
    {
        var e = await CrearAsync(claves: new ClavePorEmpresa(new() { ["EMPRESA DE PRUEBA"] = "clave-de-la-empresa" }));
        var d = await NuevoDocumentoAsync(e);
        await e.Servicio.EmitirAsync(Ref(d), default);

        var r = await e.Servicio.CancelarAsync(Ref(d), "02", null, default);

        Assert.Equal(TipoResultadoDocumento.Hecho, r.Tipo);
        Assert.Equal("clave-de-la-empresa", e.Gateway.ClaveAlCancelar);
    }

    [Fact]
    public async Task Al_cancelar_un_borrador_sin_timbrar_no_se_entrega_la_contrasena()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);

        await e.Servicio.CancelarAsync(Ref(d), null, null, default);

        Assert.Null(e.Gateway.ClaveAlCancelar);
    }

    [Fact]
    public async Task Si_Comercial_pide_la_contrasena_para_cancelar_el_mensaje_dice_donde_guardarla()
    {
        var e = await CrearAsync(clave: null);
        var d = await NuevoDocumentoAsync(e);
        await e.Memoria.EmitirAsync(d, string.Empty, default);
        e.Gateway.RechazoAlCancelar = new ResultadoDocumento(
            TipoResultadoDocumento.ErrorSdk,
            Mensaje: "fCancelaDocumentoConMotivo = 130229: La contraseña privada es obligatoria",
            CodigoSdk: 130229);

        var r = await e.Servicio.CancelarAsync(Ref(d), "02", null, default);

        Assert.Equal(130229, r.CodigoSdk);
        Assert.Equal("fCancelaDocumentoConMotivo = 130229: La contraseña privada es obligatoria. Guarde en la aplicación Acusa Worker la contraseña del certificado de EMPRESA DE PRUEBA.", r.Mensaje);
    }

    [Fact]
    public async Task No_se_timbra_dos_veces_y_el_segundo_intento_no_toca_el_gateway()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);
        await e.Servicio.EmitirAsync(Ref(d), default);

        var r = await e.Servicio.EmitirAsync(Ref(d), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, r.Tipo);
        Assert.Contains("ya está timbrado", r.Mensaje!);
        Assert.Single(e.Gateway.Llamadas);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Sin_la_clave_del_certificado_no_se_timbra(string? clave)
    {
        var e = await CrearAsync(clave: clave);
        var d = await NuevoDocumentoAsync(e);

        var r = await e.Servicio.EmitirAsync(Ref(d), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, r.Tipo);
        Assert.Contains("contraseña del certificado", r.Mensaje!);
        Assert.Empty(e.Gateway.Llamadas);
    }

    [Fact]
    public async Task Timbrar_un_documento_inexistente_devuelve_no_encontrado()
    {
        var e = await CrearAsync();

        var r = await e.Servicio.EmitirAsync(new ReferenciaDocumento(null, "FAC", "A", 99), default);

        Assert.Equal(TipoResultadoDocumento.NoEncontrado, r.Tipo);
        Assert.Empty(e.Gateway.Llamadas);
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData("FAC", 0)]
    [InlineData("FAC", -1)]
    public async Task La_referencia_incompleta_se_rechaza_antes_de_buscar(string concepto, long folio)
    {
        var e = await CrearAsync();

        var r = await e.Servicio.EmitirAsync(new ReferenciaDocumento(null, concepto, "A", folio), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, r.Tipo);
    }

    [Fact]
    public async Task Cancelar_un_timbrado_exige_un_motivo_del_sat()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);
        await e.Servicio.EmitirAsync(Ref(d), default);

        foreach (var motivo in new string?[] { null, "", "05", "1", "dos" })
        {
            var r = await e.Servicio.CancelarAsync(Ref(d), motivo, null, default);
            Assert.Equal(TipoResultadoDocumento.Invalido, r.Tipo);
        }

        Assert.Single(e.Gateway.Llamadas); // solo el timbrado
    }

    [Fact]
    public async Task El_motivo_01_pide_el_uuid_que_sustituye_y_los_demas_no_lo_admiten()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);
        await e.Servicio.EmitirAsync(Ref(d), default);

        var sinUuid = await e.Servicio.CancelarAsync(Ref(d), "01", null, default);
        var uuidMalo = await e.Servicio.CancelarAsync(Ref(d), "01", "no-es-un-uuid", default);
        var uuidDeMas = await e.Servicio.CancelarAsync(Ref(d), "02", Uuid, default);

        Assert.All(new[] { sinUuid, uuidMalo, uuidDeMas }, r => Assert.Equal(TipoResultadoDocumento.Invalido, r.Tipo));
        Assert.Single(e.Gateway.Llamadas);
    }

    [Theory]
    [InlineData("02", null)]
    [InlineData("03", null)]
    [InlineData("04", null)]
    [InlineData("01", Uuid)]
    public async Task Cancelar_un_timbrado_con_motivo_valido_lo_marca_cancelado(string motivo, string? uuid)
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);
        await e.Servicio.EmitirAsync(Ref(d), default);

        var r = await e.Servicio.CancelarAsync(Ref(d), motivo, uuid, default);

        Assert.Equal(TipoResultadoDocumento.Hecho, r.Tipo);
        Assert.True(r.Documento!.Cancelado);
        Assert.Equal(motivo, e.Gateway.MotivoRecibido);
    }

    [Fact]
    public async Task Cancelar_un_borrador_sin_timbrar_no_pide_motivo_ni_avisa_al_sat()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);

        var r = await e.Servicio.CancelarAsync(Ref(d), null, null, default);

        Assert.Equal(TipoResultadoDocumento.Hecho, r.Tipo);
        Assert.True(r.Documento!.Cancelado);
        Assert.Null(e.Gateway.MotivoRecibido);
    }

    [Fact]
    public async Task Un_documento_cancelado_no_se_cancela_ni_se_timbra_otra_vez()
    {
        var e = await CrearAsync();
        var d = await NuevoDocumentoAsync(e);
        await e.Servicio.CancelarAsync(Ref(d), null, null, default);

        var cancela = await e.Servicio.CancelarAsync(Ref(d), null, null, default);
        var timbra = await e.Servicio.EmitirAsync(Ref(d), default);

        Assert.Equal(TipoResultadoDocumento.Invalido, cancela.Tipo);
        Assert.Equal(TipoResultadoDocumento.Invalido, timbra.Tipo);
        Assert.Single(e.Gateway.Llamadas); // solo la primera cancelación
    }

    // ---- Ejecutor del worker: lo que ve quien manda la orden ----

    private static async Task<(Ejecutor Ejecutor, Escenario Escenario)> EjecutorAsync(bool timbrado = true)
    {
        var e = await CrearAsync(timbrado: timbrado);
        var sesion = new SesionSimulada("EMPRESA DE PRUEBA");
        sesion.Iniciar();
        return (new Ejecutor(null!, null!, e.Servicio), e);
    }

    private static TareaAsignada Tarea(string tipo, string json) =>
        new("t1", tipo, "EMPRESA DE PRUEBA", JsonDocument.Parse(json).RootElement.Clone());

    [Fact]
    public async Task El_ejecutor_timbra_y_devuelve_el_uuid_en_el_resultado()
    {
        var (ejecutor, e) = await EjecutorAsync();
        var d = await NuevoDocumentoAsync(e);

        var r = await ejecutor.EjecutarAsync(Tarea(Operaciones.DocumentoEmitir, $$"""{"concepto":"FAC","serie":"A","folio":{{d.Folio}}}"""), default);

        Assert.True(r.Exito);
        Assert.False(string.IsNullOrWhiteSpace(r.Datos!.Value.GetProperty("uuid").GetString()));
    }

    [Fact]
    public async Task El_ejecutor_acepta_documentoId()
    {
        var (ejecutor, e) = await EjecutorAsync();
        var d = await NuevoDocumentoAsync(e);

        var r = await ejecutor.EjecutarAsync(Tarea(Operaciones.DocumentoEmitir, $$"""{"documentoId":{{d.Id}}}"""), default);

        Assert.True(r.Exito);
    }

    [Fact]
    public async Task El_ejecutor_cancela_con_motivo_y_uuid_sustituto()
    {
        var (ejecutor, e) = await EjecutorAsync();
        var d = await NuevoDocumentoAsync(e);
        await ejecutor.EjecutarAsync(Tarea(Operaciones.DocumentoEmitir, $$"""{"documentoId":{{d.Id}}}"""), default);

        var r = await ejecutor.EjecutarAsync(Tarea(Operaciones.DocumentoCancelar, $$"""{"documentoId":{{d.Id}},"motivo":"01","uuidSustituto":"{{Uuid}}"}"""), default);

        Assert.True(r.Exito);
        Assert.True(r.Datos!.Value.GetProperty("documento").GetProperty("cancelado").GetBoolean());
    }

    [Fact]
    public async Task El_ejecutor_explica_por_que_no_timbra_cuando_el_candado_esta_cerrado()
    {
        var (ejecutor, e) = await EjecutorAsync(timbrado: false);
        var d = await NuevoDocumentoAsync(e);

        var r = await ejecutor.EjecutarAsync(Tarea(Operaciones.DocumentoEmitir, $$"""{"documentoId":{{d.Id}}}"""), default);

        Assert.False(r.Exito);
        Assert.Contains("PermitirTimbrado", r.Error!);
    }

    // ---- Catálogo y configuración ----

    [Fact]
    public void Emitir_y_cancelar_estan_disponibles_en_el_catalogo_con_ejemplo()
    {
        foreach (var tipo in new[] { Operaciones.DocumentoEmitir, Operaciones.DocumentoCancelar })
        {
            var info = CatalogoOperaciones.Buscar(tipo)!;
            Assert.NotNull(info.Ejemplo);
            Assert.Contains(tipo, Operaciones.Soportadas);
            Assert.False(Operaciones.EsLectura(tipo)); // son escrituras: nunca se reintentan solas
        }
    }

    [Fact]
    public void El_timbrado_exige_escritura_y_documentos_en_la_configuracion()
    {
        Assert.Null(new OpcionesContpaqi().ValidarTimbrado());
        Assert.NotNull(new OpcionesContpaqi { PermitirEscritura = false }.ValidarTimbrado());
        Assert.NotNull(new OpcionesContpaqi { PermitirDocumentos = false }.ValidarTimbrado());
        Assert.Null(new OpcionesContpaqi { PermitirTimbrado = true, PermitirEscritura = true, PermitirDocumentos = true }.ValidarTimbrado());
    }

    [Fact]
    public void La_configuracion_del_worker_habilita_escritura_documentos_y_timbrado_por_defecto()
    {
        var opciones = new OpcionesContpaqi();
        Assert.True(opciones.PermitirEscritura && opciones.PermitirDocumentos && opciones.PermitirTimbrado);
        Assert.False(new PoliticaEscritura(true, true).PermitidaTimbrado);
    }
}

public class MultiempresaTests
{
    [Fact]
    public void LaPrincipalVaPrimeroYNoSeRepiten()
    {
        var o = new Acusa.Sdk.Application.OpcionesContpaqi
        {
            RutaEmpresa = @"C:\Compac\Empresas\adPRINCIPAL",
            Empresas = ["adOTRA", "ADPRINCIPAL", "adTERCERA", " "],
        };
        Assert.Equal(["adPRINCIPAL", "adOTRA", "adTERCERA"], o.EmpresasAtendidas);
        Assert.Equal(@"C:\Compac\Empresas\adOTRA", o.RutaDe("adOTRA"));
    }

    [Fact]
    public void SinListaSoloAtiendeLaPrincipal()
    {
        var o = new Acusa.Sdk.Application.OpcionesContpaqi { RutaEmpresa = @"C:\Compac\Empresas\adUNICA" };
        Assert.Equal(["adUNICA"], o.EmpresasAtendidas);
    }

    [Fact]
    public async Task LaSesionSimuladaCambiaDeEmpresa()
    {
        var s = new Acusa.Sdk.Application.Simulado.SesionSimulada(@"C:\Compac\Empresas\adUNO");
        s.Iniciar();
        Assert.Null(await s.CambiarEmpresaAsync(@"C:\Compac\Empresas\adDOS"));
        Assert.Equal(@"C:\Compac\Empresas\adDOS", s.Estado.Empresa);
    }
}
