using System.Globalization;
using System.Text.Json.Nodes;
using Acusa.Contrato;
using Acusa.Orquestador.Facturacion;

namespace Acusa.Orquestador.Rest;

public static partial class ApiRest
{
    private const string ConceptoPagoPorOmision = "10";
    private const string FormaPagoPorDefinir = "99";
    private const string RelacionNotaCredito = "01";
    private const int MaximoFacturasPorAbono = 50;
    private const string MensajeWorkerAnterior =
        "El worker de esta empresa es de una versión anterior y todavía no realiza esta operación; instale la versión más reciente y vuelva a intentar.";

    private sealed record TipoAbono(string Nombre, string Sufijo, string? ConceptoPorOmision, bool EsNotaCredito);

    private static readonly TipoAbono s_pago = new("un pago", "pago", ConceptoPagoPorOmision, false);
    private static readonly TipoAbono s_notaCredito = new("una nota de crédito", "nota-credito", null, true);

    private static void MapearAbonos(RouteGroupBuilder porEmpresa)
    {
        RutaDeEmpresa(porEmpresa, "POST", "/pagos/crear", true, contexto => CrearAbonoAsync(contexto, s_pago));
        RutaDeEmpresa(porEmpresa, "POST", "/notas-credito/crear", true, contexto => CrearAbonoAsync(contexto, s_notaCredito));
    }

    private static async Task<IResult> CrearAbonoAsync(Contexto contexto, TipoAbono tipo)
    {
        var cuerpo = contexto.Cuerpo!;
        var errores = Requeridos(cuerpo, ("fecha", "Fecha"), ("formaPago", "Forma de pago"));
        ValidarFechaYFormaPago(cuerpo, tipo, errores);

        var concepto = Texto(cuerpo["concepto"])?.Trim();
        if (string.IsNullOrEmpty(concepto))
        {
            concepto = tipo.ConceptoPorOmision;
        }

        if (concepto is null)
        {
            errores.Add("El campo Concepto no puede estar vacío");
        }

        if (Texto(cuerpo["referencia"])?.Trim() is { Length: > LongitudMaximaReferencia })
        {
            errores.Add($"Referencia admite hasta {LongitudMaximaReferencia} caracteres");
        }

        var clienteCodigo = ResolverCodigo(contexto, cuerpo, "clienteId", "clienteCodigo", TipoCliente, "Cliente", errores);
        var (idMoneda, tipoCambio) = OpcionesFactura.LeerMoneda(cuerpo, errores);
        var facturas = LeerFacturas(contexto, cuerpo, errores);
        var importe = LeerImporte(cuerpo, facturas, errores);
        var tipoRelacion = LeerTipoRelacion(cuerpo, tipo, errores);
        var usoCfdi = LeerUsoCfdi(cuerpo, errores);
        if (errores.Count > 0)
        {
            return Errores.Validacion(errores);
        }

        if (tipo.EsNotaCredito && usoCfdi is not null)
        {
            var actualizacion = await contexto.Ejecutar(Operaciones.ClienteActualizar, new { codigo = clienteCodigo, usoCfdi }, contexto.LlaveCon("cliente"));
            if (!actualizacion.Ok && !actualizacion.EnCurso)
            {
                return Responder(contexto, actualizacion);
            }
        }

        var referencia = ReferenciaNueva(contexto);
        var llave = contexto.LlaveCon(tipo.Sufijo);
        var conReferenciaPedida = false;
        if (Texto(cuerpo["referencia"])?.Trim() is { Length: > 0 } referenciaPedida)
        {
            referencia = referenciaPedida.ToUpperInvariant();
            llave = $"referencia:{contexto.Empresa}:{referencia}:{tipo.Sufijo}";
            conReferenciaPedida = true;
        }

        var datos = new JsonObject
        {
            ["concepto"] = concepto,
            ["serie"] = Texto(cuerpo["serie"])?.Trim(),
            ["clienteCodigo"] = clienteCodigo,
            ["referencia"] = referencia,
            ["fecha"] = Texto(cuerpo["fecha"]),
            ["formaPago"] = Texto(cuerpo["formaPago"]),
            ["importe"] = importe,
            ["facturas"] = new JsonArray(facturas.Select(factura => (JsonNode)new JsonObject
            {
                ["concepto"] = factura.Concepto,
                ["serie"] = factura.Serie,
                ["folio"] = factura.Folio,
                ["importe"] = factura.Importe,
            }).ToArray()),
        };
        OpcionesFactura.AgregarMoneda(datos, idMoneda, tipoCambio);
        if (tipoRelacion is not null)
        {
            datos["tipoRelacion"] = tipoRelacion;
        }

        var creacion = await contexto.Ejecutar(Operaciones.AbonoCrear, datos, llave);
        if (conReferenciaPedida && creacion.Error == EjecutorCola.MensajeOrdenCambiada)
        {
            return Errores.Json(
                409,
                $"Ya existe {tipo.Nombre} con la referencia {referencia} en esta empresa con otros datos; para repetir la petición envíe los mismos datos o use otra referencia.",
                codigo: CodigosError.Conflicto,
                tareaId: creacion.TareaId);
        }

        return await ResponderDocumentoCreado(contexto, creacion, concepto!);
    }

    private static void ValidarFechaYFormaPago(JsonObject cuerpo, TipoAbono tipo, List<string> errores)
    {
        if (Texto(cuerpo["fecha"]) is { Length: > 0 } fecha && !DateOnly.TryParseExact(fecha, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            errores.Add("Fecha debe tener el formato aaaa-mm-dd");
        }

        var formaPago = Texto(cuerpo["formaPago"]);
        if (!string.IsNullOrEmpty(formaPago) && !FacturacionServicio.FormasDePago.ContainsKey(formaPago))
        {
            errores.Add("Forma de pago no es una clave del SAT");
        }

        if (!tipo.EsNotaCredito && formaPago == FormaPagoPorDefinir)
        {
            errores.Add("La forma de pago de un pago no puede ser 99 (por definir)");
        }
    }

    private static List<(string Concepto, string? Serie, long Folio, decimal Importe)> LeerFacturas(Contexto contexto, JsonObject cuerpo, List<string> errores)
    {
        var facturas = new List<(string Concepto, string? Serie, long Folio, decimal Importe)>();
        var elementos = (cuerpo["facturas"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (elementos.Count is 0 or > MaximoFacturasPorAbono)
        {
            errores.Add($"Facturas: se envían entre 1 y {MaximoFacturasPorAbono}");
            return facturas;
        }

        var vistas = new HashSet<long>();
        for (var indice = 0; indice < elementos.Count; indice++)
        {
            var etiqueta = $"Factura {indice + 1}";
            var idTexto = Texto(elementos[indice]["documentoId"]);
            if (!long.TryParse(idTexto, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                || contexto.Almacen.BuscarRecurso(contexto.Quien.ClienteId, TipoDocumento, id) is not { } recurso
                || !string.Equals(recurso.Empresa, contexto.Empresa, StringComparison.OrdinalIgnoreCase))
            {
                errores.Add($"{etiqueta}: no existe el documento {idTexto} en la empresa {contexto.Empresa}");
                continue;
            }

            if (!vistas.Add(id))
            {
                errores.Add($"{etiqueta}: el documento {id} está repetido en la lista");
                continue;
            }

            if (Numero(elementos[indice]["importe"]) is not { } importe || importe <= 0)
            {
                errores.Add($"{etiqueta}: importe debe ser mayor que 0");
                continue;
            }

            var documento = Documento(recurso);
            facturas.Add((documento.Concepto, documento.Serie, documento.Folio, importe));
        }

        return facturas;
    }

    private static decimal LeerImporte(JsonObject cuerpo, List<(string Concepto, string? Serie, long Folio, decimal Importe)> facturas, List<string> errores)
    {
        var suma = facturas.Sum(factura => factura.Importe);
        if (cuerpo["importe"] is null)
        {
            return suma;
        }

        if (Numero(cuerpo["importe"]) is not { } importe || importe <= 0)
        {
            errores.Add("Importe debe ser mayor que 0");
            return suma;
        }

        if (importe < suma)
        {
            errores.Add("Importe no puede ser menor que la suma de los importes de las facturas");
        }

        return importe;
    }

    private static string? LeerTipoRelacion(JsonObject cuerpo, TipoAbono tipo, List<string> errores)
    {
        if (!tipo.EsNotaCredito)
        {
            return null;
        }

        var tipoRelacion = Texto(cuerpo["tipoRelacion"])?.Trim();
        if (string.IsNullOrEmpty(tipoRelacion))
        {
            return RelacionNotaCredito;
        }

        if (!OpcionesFactura.TipoRelacionValido(tipoRelacion))
        {
            errores.Add("tipoRelacion es una clave del SAT de 01 a 07 (01 nota de crédito, 03 devolución)");
        }

        return tipoRelacion;
    }

    private static string? LeerUsoCfdi(JsonObject cuerpo, List<string> errores)
    {
        var usoCfdi = Texto(cuerpo["usoCfdi"])?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(usoCfdi))
        {
            return null;
        }

        if (!FacturacionServicio.UsosCfdi.ContainsKey(usoCfdi))
        {
            errores.Add("Uso de CFDI no es una clave del SAT");
        }

        return usoCfdi;
    }

    private static async Task<IResult> ResponderDocumentoCreado(Contexto contexto, ResultadoOrden creacion, string concepto)
    {
        if (WorkerSinOperacion(creacion))
        {
            return Errores.Json(422, MensajeWorkerAnterior, codigo: CodigosError.OperacionFallida, tareaId: creacion.TareaId);
        }

        if (!creacion.Ok || ClaveDeDocumento(creacion.Datos, concepto) is not { } clave)
        {
            return Responder(contexto, creacion, 201);
        }

        var id = contexto.Almacen.RegistrarRecurso(contexto.Quien.ClienteId, TipoDocumento, contexto.Empresa, clave);
        if (!creacion.Repetida)
        {
            return Responder(contexto, creacion, 201, id);
        }

        var documento = DocumentoDeClave(clave);
        var estadoActual = await contexto.Ejecutar(
            Operaciones.DocumentoLeer,
            new { concepto = documento.Concepto, serie = documento.Serie, folio = documento.Folio },
            null);
        if (!estadoActual.Ok)
        {
            return Responder(contexto, creacion, 201, id);
        }

        return Responder(contexto, estadoActual with { TareaId = creacion.TareaId }, 201, id);
    }
}
