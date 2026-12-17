using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Acusa.Contrato;
using Acusa.Orquestador.Facturacion;

namespace Acusa.Orquestador.Rest;

/// <summary>
/// Edición de facturas sin timbrar: consultar, agregar, actualizar y eliminar movimientos; actualizar los datos generales y
/// eliminar la factura. El worker rechaza la operación si la factura ya está timbrada o cancelada.
/// </summary>
public static partial class ApiRest
{
    private const int LongitudMaximaObservacionesDocumento = 1000;
    private const string PrefijoDelMovimiento = "Movimiento";
    private const string MensajeCambioDeProducto = "Para cambiar el producto, elimine el movimiento y agregue otro";

    private static readonly string[] CamposPorcentaje = ["ivaPorcentaje", "retencionIvaPorcentaje", "iepsPorcentaje"];
    private static readonly string[] CamposNumericosDelMovimiento = ["unidades", "precio", "ivaPorcentaje", "retencionIvaPorcentaje", "iepsPorcentaje"];

    /// <summary>Un movimiento pedido con el formato de documentos/crear, ya validado.</summary>
    private sealed record MovimientoPedido(
        string? ProductoCodigo,
        decimal? Unidades,
        decimal? Precio,
        string Almacen,
        decimal? Iva,
        decimal? RetencionIva,
        decimal? Ieps,
        string? Observaciones);

    private static void MapearEdicionDeDocumentos(WebApplication aplicacion)
    {
        RutaDeRecurso(aplicacion, "GET", "/api/documentos/{id:long}/movimientos/consultar", TipoDocumento, false, ConsultarMovimientosAsync);
        RutaDeRecurso(aplicacion, "POST", "/api/documentos/{id:long}/movimientos/agregar", TipoDocumento, true, AgregarMovimientoAsync);
        RutaDeRecurso(aplicacion, "PATCH", "/api/documentos/{id:long}/movimientos/{movimientoId:int}/actualizar", TipoDocumento, true, ActualizarMovimientoAsync);
        RutaDeRecurso(aplicacion, "DELETE", "/api/documentos/{id:long}/movimientos/{movimientoId:int}/eliminar", TipoDocumento, false, EliminarMovimientoAsync);
        RutaDeRecurso(aplicacion, "PATCH", "/api/documentos/{id:long}/actualizar", TipoDocumento, true, ActualizarDocumentoAsync);
        RutaDeRecurso(aplicacion, "DELETE", "/api/documentos/{id:long}/eliminar", TipoDocumento, false, EliminarDocumentoAsync);
    }

    /// <summary>
    /// Lee y valida un movimiento con el formato de documentos/crear. Los errores empiezan con <paramref name="prefijo"/>, por
    /// ejemplo «Movimiento 2».
    /// </summary>
    /// <param name="precioObligatorio">En una factura en otra moneda el precio del producto no sirve: hay que enviarlo.</param>
    private static MovimientoPedido LeerMovimiento(Contexto contexto, JsonObject movimiento, string prefijo, bool precioObligatorio, List<string> errores)
    {
        var productoCodigo = ResolverCodigo(contexto, movimiento, "productoId", "productoCodigo", TipoProducto, $"{prefijo}: producto", errores);
        if (Numero(movimiento["unidades"]) is not > 0)
        {
            errores.Add($"{prefijo}: unidades debe ser mayor que 0");
        }

        if (Numero(movimiento["precio"]) is < 0)
        {
            errores.Add($"{prefijo}: precio debe ser 0 o mayor");
        }

        if (precioObligatorio && Numero(movimiento["precio"]) is null)
        {
            errores.Add($"{prefijo}: precio es obligatorio cuando idMoneda no es 1, porque el precio del producto puede estar en otra moneda");
        }

        ValidarPorcentajes(movimiento, prefijo, errores);
        var almacen = contexto.Opciones.FacturacionAlmacen;
        if (Texto(movimiento["almacen"]) is { Length: > 0 } almacenPedido)
        {
            almacen = almacenPedido.Trim();
        }

        return new MovimientoPedido(
            productoCodigo,
            Numero(movimiento["unidades"]),
            Numero(movimiento["precio"]),
            almacen,
            Numero(movimiento["ivaPorcentaje"]),
            Numero(movimiento["retencionIvaPorcentaje"]),
            Numero(movimiento["iepsPorcentaje"]),
            ObservacionesDelMovimiento(movimiento, prefijo, errores));
    }

    private static void ValidarPorcentajes(JsonObject movimiento, string prefijo, List<string> errores)
    {
        foreach (var campo in CamposPorcentaje)
        {
            if (Numero(movimiento[campo]) is < 0 or > 100)
            {
                errores.Add($"{prefijo}: {campo} debe estar entre 0 y 100");
            }
        }
    }

    private static string? ObservacionesDelMovimiento(JsonObject movimiento, string prefijo, List<string> errores)
    {
        string? observaciones = null;
        if (Texto(movimiento["observaciones"])?.Trim() is { Length: > 0 } observacionesPedidas)
        {
            observaciones = observacionesPedidas;
        }

        if (observaciones is { Length: > LongitudMaximaObservacionesMovimiento })
        {
            errores.Add($"{prefijo}: observaciones admite hasta {LongitudMaximaObservacionesMovimiento} caracteres");
        }

        return observaciones;
    }

    /// <summary>
    /// Los movimientos como los recibe el worker. Al que no trae precio se le pone el precio actual del producto (precio1 en
    /// CONTPAQi Comercial), que se consulta una sola vez por producto. Si falla una consulta, regresa la respuesta de error.
    /// </summary>
    private static async Task<(List<object> Partidas, IResult? Error)> PartidasConPrecioAsync(Contexto contexto, IReadOnlyList<MovimientoPedido> pedidos)
    {
        var partidas = new List<object>();
        var preciosDeProducto = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var partida in pedidos)
        {
            var precio = partida.Precio;
            if (precio is null)
            {
                if (!preciosDeProducto.TryGetValue(partida.ProductoCodigo!, out var precioDelProducto))
                {
                    var producto = await contexto.Ejecutar(Operaciones.ProductoLeer, new { codigo = partida.ProductoCodigo }, null);
                    if (!producto.Ok)
                    {
                        return ([], Responder(contexto, producto));
                    }

                    if (producto.Datos is not { ValueKind: JsonValueKind.Object } datosDelProducto
                        || !datosDelProducto.TryGetProperty("precio1", out var precio1)
                        || precio1.ValueKind != JsonValueKind.Number)
                    {
                        return ([], Errores.Validacion([$"El producto {partida.ProductoCodigo} no tiene precio en CONTPAQi Comercial; envíe el precio en el movimiento"]));
                    }

                    precioDelProducto = precio1.GetDecimal();
                    preciosDeProducto[partida.ProductoCodigo!] = precioDelProducto;
                }

                precio = precioDelProducto;
            }

            partidas.Add(new
            {
                productoCodigo = partida.ProductoCodigo,
                unidades = partida.Unidades,
                precio,
                almacen = partida.Almacen,
                ivaPorcentaje = partida.Iva,
                retencionIvaPorcentaje = partida.RetencionIva,
                iepsPorcentaje = partida.Ieps,
                observaciones = partida.Observaciones,
            });
        }

        return (partidas, null);
    }

    private static async Task<IResult> ConsultarMovimientosAsync(Contexto contexto)
    {
        var lectura = await contexto.Ejecutar(Operaciones.MovimientosLeer, DatosDelDocumento(contexto.Recurso!), null);
        return ResponderEdicion(contexto, lectura, 200);
    }

    /// <summary>
    /// Mismo formato y validaciones que un movimiento de documentos/crear. Sin precio se usa el del producto, salvo que la factura
    /// esté en otra moneda: para saberlo se lee la factura.
    /// </summary>
    private static async Task<IResult> AgregarMovimientoAsync(Contexto contexto)
    {
        var errores = new List<string>();
        var pedido = LeerMovimiento(contexto, contexto.Cuerpo!, PrefijoDelMovimiento, false, errores);
        if (errores.Count > 0)
        {
            return Errores.Validacion(errores);
        }

        if (pedido.Precio is null)
        {
            var lectura = await contexto.Ejecutar(Operaciones.DocumentoLeer, DatosDelDocumento(contexto.Recurso!), null);
            if (!lectura.Ok)
            {
                return Responder(contexto, lectura, 200, contexto.Recurso!.Id);
            }

            if (MonedaDe(lectura) != OpcionesFactura.MonedaPesos)
            {
                return Errores.Validacion([$"{PrefijoDelMovimiento}: precio es obligatorio cuando idMoneda no es 1, porque el precio del producto puede estar en otra moneda"]);
            }
        }

        var (partidas, errorDelPrecio) = await PartidasConPrecioAsync(contexto, [pedido]);
        if (errorDelPrecio is not null)
        {
            return errorDelPrecio;
        }

        var datos = DatosDelDocumento(contexto.Recurso!);
        datos["movimiento"] = JsonSerializer.SerializeToNode(partidas[0]);
        var agregado = await contexto.Ejecutar(Operaciones.MovimientoAgregar, datos, contexto.Llave);
        return ResponderEdicion(contexto, agregado, 201);
    }

    /// <summary>Unidades, precio, porcentajes y observaciones; todos opcionales, al menos uno. El producto no se cambia.</summary>
    private static async Task<IResult> ActualizarMovimientoAsync(Contexto contexto)
    {
        var cuerpo = contexto.Cuerpo!;
        var errores = new List<string>();
        var idMovimiento = IdMovimientoDeLaRuta(contexto, errores);
        if (cuerpo["productoId"] is not null || cuerpo["productoCodigo"] is not null)
        {
            errores.Add(MensajeCambioDeProducto);
        }

        foreach (var campo in CamposNumericosDelMovimiento)
        {
            if (cuerpo[campo] is not null && Numero(cuerpo[campo]) is null)
            {
                errores.Add($"{PrefijoDelMovimiento}: {campo} debe ser un número");
            }
        }

        if (cuerpo["unidades"] is not null && Numero(cuerpo["unidades"]) is <= 0)
        {
            errores.Add($"{PrefijoDelMovimiento}: unidades debe ser mayor que 0");
        }

        if (Numero(cuerpo["precio"]) is < 0)
        {
            errores.Add($"{PrefijoDelMovimiento}: precio debe ser 0 o mayor");
        }

        ValidarPorcentajes(cuerpo, PrefijoDelMovimiento, errores);
        var observaciones = ObservacionesDelMovimiento(cuerpo, PrefijoDelMovimiento, errores);
        var datos = DatosDelDocumento(contexto.Recurso!);
        datos["movimientoId"] = idMovimiento;
        foreach (var campo in CamposNumericosDelMovimiento)
        {
            if (Numero(cuerpo[campo]) is { } valor)
            {
                datos[campo] = valor;
            }
        }

        if (observaciones is not null)
        {
            datos["observaciones"] = observaciones;
        }

        if (!CamposNumericosDelMovimiento.Any(campo => cuerpo[campo] is not null) && observaciones is null)
        {
            errores.Add("No hay datos que actualizar: indique unidades, precio, ivaPorcentaje, retencionIvaPorcentaje, iepsPorcentaje u observaciones");
        }

        if (errores.Count > 0)
        {
            return Errores.Validacion(errores);
        }

        var actualizado = await contexto.Ejecutar(Operaciones.MovimientoActualizar, datos, contexto.Llave);
        return ResponderEdicion(contexto, actualizado, 200);
    }

    private static async Task<IResult> EliminarMovimientoAsync(Contexto contexto)
    {
        var errores = new List<string>();
        var idMovimiento = IdMovimientoDeLaRuta(contexto, errores);
        if (errores.Count > 0)
        {
            return Errores.Validacion(errores);
        }

        var datos = DatosDelDocumento(contexto.Recurso!);
        datos["movimientoId"] = idMovimiento;
        var eliminado = await contexto.Ejecutar(Operaciones.MovimientoEliminar, datos, contexto.Llave);
        return ResponderEdicion(contexto, eliminado, 200);
    }

    /// <summary>
    /// Referencia, fecha, forma y método de pago u observaciones, con las mismas claves del SAT que al crear. Si solo cambia la
    /// forma o el método de pago, se revisa la combinación con el valor que ya tiene la factura.
    /// </summary>
    private static async Task<IResult> ActualizarDocumentoAsync(Contexto contexto)
    {
        var cuerpo = contexto.Cuerpo!;
        var errores = new List<string>();
        var referencia = TextoPedido(cuerpo, "referencia")?.ToUpperInvariant();
        var fecha = TextoPedido(cuerpo, "fecha");
        var formaPago = TextoPedido(cuerpo, "formaPago");
        var metodoPago = TextoPedido(cuerpo, "metodoPago")?.ToUpperInvariant();
        var observaciones = TextoPedido(cuerpo, "observaciones");
        if (referencia is null && fecha is null && formaPago is null && metodoPago is null && observaciones is null)
        {
            errores.Add("No hay datos que actualizar: indique referencia, fecha, formaPago, metodoPago u observaciones");
        }

        if (referencia is { Length: > LongitudMaximaReferencia })
        {
            errores.Add($"Referencia admite hasta {LongitudMaximaReferencia} caracteres");
        }

        if (fecha is not null && !DateOnly.TryParseExact(fecha, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            errores.Add("Fecha debe tener el formato aaaa-mm-dd");
        }

        if (formaPago is not null && !FacturacionServicio.FormasDePago.ContainsKey(formaPago))
        {
            errores.Add("Forma de pago no es una clave del SAT");
        }

        if (metodoPago is not null and not (OpcionesFactura.UnaExhibicion or OpcionesFactura.Parcialidades))
        {
            errores.Add("metodoPago debe ser PUE o PPD");
        }

        if (observaciones is { Length: > LongitudMaximaObservacionesDocumento })
        {
            errores.Add($"Observaciones admite hasta {LongitudMaximaObservacionesDocumento} caracteres");
        }

        if (errores.Count > 0)
        {
            return Errores.Validacion(errores);
        }

        if (formaPago is not null || metodoPago is not null)
        {
            var combinacion = new JsonObject { ["formaPago"] = formaPago, ["metodoPago"] = metodoPago };
            if (formaPago is null || metodoPago is null)
            {
                var lectura = await contexto.Ejecutar(Operaciones.DocumentoLeer, DatosDelDocumento(contexto.Recurso!), null);
                if (!lectura.Ok)
                {
                    return Responder(contexto, lectura, 200, contexto.Recurso!.Id);
                }

                combinacion = CombinacionDePago(lectura, formaPago, metodoPago);
            }

            if (combinacion is not null)
            {
                OpcionesFactura.LeerMetodoPago(combinacion, errores);
            }

            if (errores.Count > 0)
            {
                return Errores.Validacion(errores);
            }
        }

        var datos = DatosDelDocumento(contexto.Recurso!);
        foreach (var (campo, valor) in new[] { ("referencia", referencia), ("fecha", fecha), ("formaPago", formaPago), ("metodoPago", metodoPago), ("observaciones", observaciones) })
        {
            if (valor is not null)
            {
                datos[campo] = valor;
            }
        }

        var actualizado = await contexto.Ejecutar(Operaciones.DocumentoActualizar, datos, contexto.Llave);
        return ResponderEdicion(contexto, actualizado, 200);
    }

    /// <summary>
    /// Forma y método de pago como quedarían: lo pedido y, lo que no se pide, lo que ya tiene la factura. <c>null</c> si la lectura
    /// no trae la forma de pago (un worker anterior a 1.5.0, que de todos modos no actualiza la factura).
    /// </summary>
    private static JsonObject? CombinacionDePago(ResultadoOrden lectura, string? formaPago, string? metodoPago)
    {
        if (lectura.Datos is not { ValueKind: JsonValueKind.Object } documento || !Propiedad(documento, "formaPago", out var formaActual))
        {
            return null;
        }

        string? metodoActual = null;
        if (Propiedad(documento, "metodoPago", out var valorMetodo) && valorMetodo.ValueKind == JsonValueKind.String)
        {
            metodoActual = valorMetodo.GetString();
        }

        string? formaGuardada = null;
        if (formaActual.ValueKind == JsonValueKind.String)
        {
            formaGuardada = formaActual.GetString();
        }

        return new JsonObject { ["formaPago"] = formaPago ?? formaGuardada, ["metodoPago"] = metodoPago ?? metodoActual };
    }

    /// <summary>Borra la factura sin timbrar y su id deja de resolverse en Acusa.</summary>
    private static async Task<IResult> EliminarDocumentoAsync(Contexto contexto)
    {
        var recurso = contexto.Recurso!;
        var eliminacion = await contexto.Ejecutar(Operaciones.DocumentoEliminar, DatosDelDocumento(recurso), contexto.Llave);
        if (eliminacion.Ok)
        {
            contexto.Almacen.QuitarRecurso(contexto.Quien.ClienteId, TipoDocumento, recurso.Id);
        }

        return ResponderEdicion(contexto, eliminacion, 200);
    }

    /// <summary>
    /// Respuesta de las operaciones de edición. Un worker anterior a 1.5.0 responde que no las implementa: se informa con un 422
    /// claro. A cada movimiento se le agrega su <c>movimientoId</c> y el <c>productoId</c> de Acusa.
    /// </summary>
    private static IResult ResponderEdicion(Contexto contexto, ResultadoOrden resultado, int estadoCorrecto)
    {
        if (WorkerSinOperacion(resultado))
        {
            return Errores.Json(422, MensajeWorkerAnterior, codigo: CodigosError.OperacionFallida, tareaId: resultado.TareaId);
        }

        if (!resultado.Ok || resultado.Datos is not { ValueKind: JsonValueKind.Object } datos)
        {
            return Responder(contexto, resultado, estadoCorrecto, contexto.Recurso!.Id);
        }

        var respuesta = JsonNode.Parse(datos.GetRawText())!.AsObject();
        if (respuesta["movimiento"] is JsonObject movimiento)
        {
            respuesta["movimiento"] = MovimientosConIds(contexto, [movimiento])[0];
        }

        if (respuesta["movimientos"] is JsonArray movimientos)
        {
            respuesta["movimientos"] = new JsonArray(MovimientosConIds(contexto, movimientos.OfType<JsonObject>().ToList()).ToArray<JsonNode?>());
        }

        return Results.Json(new { id = contexto.Recurso!.Id, tareaId = resultado.TareaId, resultado = respuesta }, statusCode: estadoCorrecto);
    }

    private static List<JsonObject> MovimientosConIds(Contexto contexto, IReadOnlyList<JsonObject> movimientos)
    {
        var codigos = movimientos
            .Select(movimiento => Texto(movimiento["productoCodigo"]))
            .OfType<string>()
            .Where(codigo => codigo.Length > 0)
            .ToList();
        var idsDeProducto = contexto.Almacen.RegistrarRecursos(contexto.Quien.ClienteId, TipoProducto, contexto.Empresa, codigos);
        var resultado = new List<JsonObject>();
        foreach (var movimiento in movimientos)
        {
            var conIds = new JsonObject { ["movimientoId"] = movimiento["id"]?.DeepClone() };
            if (Texto(movimiento["productoCodigo"]) is { Length: > 0 } codigo)
            {
                conIds["productoId"] = idsDeProducto[codigo];
            }

            foreach (var (nombre, valor) in movimiento)
            {
                if (nombre != "id")
                {
                    conIds[nombre] = valor?.DeepClone();
                }
            }

            resultado.Add(conIds);
        }

        return resultado;
    }

    private static JsonObject DatosDelDocumento(RecursoAcusa recurso)
    {
        var documento = Documento(recurso);
        return new JsonObject { ["concepto"] = documento.Concepto, ["serie"] = documento.Serie, ["folio"] = documento.Folio };
    }

    private static int IdMovimientoDeLaRuta(Contexto contexto, List<string> errores)
    {
        var texto = Convert.ToString(contexto.Http.Request.RouteValues["movimientoId"], CultureInfo.InvariantCulture);
        if (int.TryParse(texto, NumberStyles.None, CultureInfo.InvariantCulture, out var idMovimiento) && idMovimiento > 0)
        {
            return idMovimiento;
        }

        errores.Add("movimientoId debe ser un número entero mayor que 0");
        return 0;
    }

    private static int MonedaDe(ResultadoOrden lectura)
    {
        if (lectura.Datos is { ValueKind: JsonValueKind.Object } documento
            && Propiedad(documento, "idMoneda", out var moneda)
            && moneda.ValueKind == JsonValueKind.Number
            && moneda.TryGetInt32(out var idMoneda))
        {
            return idMoneda;
        }

        return OpcionesFactura.MonedaPesos;
    }

    /// <summary>El texto del campo sin espacios a los lados; <c>null</c> si no viene o viene vacío.</summary>
    private static string? TextoPedido(JsonObject cuerpo, string campo)
    {
        if (Texto(cuerpo[campo])?.Trim() is { Length: > 0 } texto)
        {
            return texto;
        }

        return null;
    }
}
