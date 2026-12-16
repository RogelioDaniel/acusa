using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Acusa.Orquestador.PacPruebas;

public sealed record CfdiTraducido(JsonObject? Cuerpo, string? Problema);

public static class CfdiParaFacturama
{
    private static readonly XNamespace Cfdi = "http://www.sat.gob.mx/cfd/4";
    private static readonly XNamespace Pagos = "http://www.sat.gob.mx/Pagos20";

    public static CfdiTraducido Traducir(string xml, Func<string, string?> uuidEnPac)
    {
        XDocument documento;
        try
        {
            documento = XDocument.Parse(xml);
        }
        catch (XmlException)
        {
            return Rechazo("El XML del documento no se pudo leer.");
        }

        var comprobante = documento.Root;
        if (comprobante is null || comprobante.Name != Cfdi + "Comprobante")
        {
            return Rechazo("El documento no es un CFDI 4.0.");
        }

        var tipo = Atributo(comprobante, "TipoDeComprobante");
        if (tipo is not ("I" or "E" or "P"))
        {
            return Rechazo($"El PAC de pruebas recibe ingresos, egresos y pagos; este CFDI es de tipo {tipo}.");
        }

        var folio = Atributo(comprobante, "Folio");
        if (string.IsNullOrWhiteSpace(folio))
        {
            return Rechazo("El CFDI no trae folio.");
        }

        var cuerpo = new JsonObject
        {
            ["NameId"] = NombreDelPdf(tipo),
            ["CfdiType"] = tipo,
            ["Folio"] = folio,
            ["Date"] = Atributo(comprobante, "Fecha"),
            ["ExpeditionPlace"] = Atributo(comprobante, "LugarExpedicion"),
        };
        AgregarTexto(cuerpo, "Serie", Atributo(comprobante, "Serie"));

        var receptor = comprobante.Element(Cfdi + "Receptor");
        if (receptor is null)
        {
            return Rechazo("El CFDI no trae receptor.");
        }

        cuerpo["Receiver"] = new JsonObject
        {
            ["Rfc"] = Atributo(receptor, "Rfc"),
            ["Name"] = Atributo(receptor, "Nombre"),
            ["CfdiUse"] = Atributo(receptor, "UsoCFDI"),
            ["FiscalRegime"] = Atributo(receptor, "RegimenFiscalReceptor"),
            ["TaxZipCode"] = Atributo(receptor, "DomicilioFiscalReceptor"),
        };

        var relacion = Relacion(comprobante, uuidEnPac);
        if (relacion.Problema is not null)
        {
            return Rechazo(relacion.Problema);
        }

        if (relacion.Nodo is not null)
        {
            cuerpo["Relations"] = relacion.Nodo;
        }

        if (tipo == "P")
        {
            var pagos = Pagos20(comprobante, uuidEnPac);
            if (pagos.Problema is not null)
            {
                return Rechazo(pagos.Problema);
            }

            cuerpo["Complemento"] = pagos.Nodo;
            return new CfdiTraducido(cuerpo, null);
        }

        AgregarTexto(cuerpo, "PaymentForm", Atributo(comprobante, "FormaPago"));
        AgregarTexto(cuerpo, "PaymentMethod", Atributo(comprobante, "MetodoPago"));
        AgregarTexto(cuerpo, "Currency", Atributo(comprobante, "Moneda"));
        AgregarTexto(cuerpo, "Exportation", Atributo(comprobante, "Exportacion"));
        AgregarTexto(cuerpo, "PaymentConditions", Atributo(comprobante, "CondicionesDePago"));
        if (Atributo(comprobante, "Moneda") is { } moneda && moneda != "MXN")
        {
            AgregarNumero(cuerpo, "ExchangeRate", Atributo(comprobante, "TipoCambio"));
        }

        if (comprobante.Element(Cfdi + "InformacionGlobal") is { } global)
        {
            cuerpo["GlobalInformation"] = new JsonObject
            {
                ["Periodicity"] = Atributo(global, "Periodicidad"),
                ["Months"] = Atributo(global, "Meses"),
                ["Year"] = Atributo(global, "Año"),
            };
        }

        var conceptos = comprobante.Element(Cfdi + "Conceptos")?.Elements(Cfdi + "Concepto").ToList() ?? [];
        if (conceptos.Count == 0)
        {
            return Rechazo("El CFDI no trae conceptos.");
        }

        var partidas = new JsonArray();
        foreach (var concepto in conceptos)
        {
            partidas.Add(Partida(concepto));
        }

        cuerpo["Items"] = partidas;
        return new CfdiTraducido(cuerpo, null);
    }

    private static string NombreDelPdf(string tipo)
    {
        if (tipo == "E")
        {
            return "2";
        }

        if (tipo == "P")
        {
            return "14";
        }

        return "1";
    }

    private static (JsonObject? Nodo, string? Problema) Relacion(XElement comprobante, Func<string, string?> uuidEnPac)
    {
        var relacionados = comprobante.Element(Cfdi + "CfdiRelacionados");
        if (relacionados is null)
        {
            return (null, null);
        }

        var cfdis = new JsonArray();
        foreach (var relacionado in relacionados.Elements(Cfdi + "CfdiRelacionado"))
        {
            var uuidOrigen = Atributo(relacionado, "UUID") ?? string.Empty;
            var uuidPac = uuidEnPac(uuidOrigen);
            if (uuidPac is null)
            {
                return (null, $"El CFDI relacionado {uuidOrigen} no está timbrado en el PAC de pruebas; timbre primero ese documento.");
            }

            cfdis.Add(new JsonObject { ["Uuid"] = uuidPac });
        }

        return (new JsonObject { ["Type"] = Atributo(relacionados, "TipoRelacion"), ["Cfdis"] = cfdis }, null);
    }

    private static JsonObject Partida(XElement concepto)
    {
        var importe = Numero(Atributo(concepto, "Importe"));
        var descuento = Numero(Atributo(concepto, "Descuento"));
        var unidad = Atributo(concepto, "Unidad");
        if (string.IsNullOrWhiteSpace(unidad))
        {
            unidad = Atributo(concepto, "ClaveUnidad");
        }

        var partida = new JsonObject
        {
            ["ProductCode"] = Atributo(concepto, "ClaveProdServ"),
            ["Description"] = Atributo(concepto, "Descripcion"),
            ["Unit"] = unidad,
            ["UnitCode"] = Atributo(concepto, "ClaveUnidad"),
            ["UnitPrice"] = Numero(Atributo(concepto, "ValorUnitario")),
            ["Quantity"] = Numero(Atributo(concepto, "Cantidad")),
            ["Subtotal"] = importe,
            ["TaxObject"] = Atributo(concepto, "ObjetoImp"),
        };
        AgregarTexto(partida, "IdentificationNumber", Atributo(concepto, "NoIdentificacion"));
        if (descuento > 0)
        {
            partida["Discount"] = descuento;
        }

        var impuestos = concepto.Element(Cfdi + "Impuestos");
        var traslados = impuestos?.Element(Cfdi + "Traslados")?.Elements(Cfdi + "Traslado") ?? [];
        var retenciones = impuestos?.Element(Cfdi + "Retenciones")?.Elements(Cfdi + "Retencion") ?? [];
        var lista = new JsonArray();
        var total = importe - descuento;
        foreach (var traslado in traslados)
        {
            var impuesto = Impuesto(traslado, "Base", "Impuesto", "TipoFactor", "TasaOCuota", "Importe", false);
            total += impuesto.Total;
            lista.Add(impuesto.Nodo);
        }

        foreach (var retencion in retenciones)
        {
            var impuesto = Impuesto(retencion, "Base", "Impuesto", "TipoFactor", "TasaOCuota", "Importe", true);
            total -= impuesto.Total;
            lista.Add(impuesto.Nodo);
        }

        if (lista.Count > 0)
        {
            partida["Taxes"] = lista;
        }

        partida["Total"] = total;
        return partida;
    }

    private static (JsonObject Nodo, decimal Total) Impuesto(XElement elemento, string campoBase, string campoImpuesto, string campoFactor, string campoTasa, string campoImporte, bool esRetencion)
    {
        var nombre = NombreDelImpuesto(Atributo(elemento, campoImpuesto));
        var importe = Numero(Atributo(elemento, campoImporte));
        var tasa = Numero(Atributo(elemento, campoTasa));
        if (Atributo(elemento, campoFactor) == "Exento")
        {
            nombre += " Exento";
            importe = 0;
            tasa = 0;
        }

        var nodo = new JsonObject
        {
            ["Name"] = nombre,
            ["Base"] = Numero(Atributo(elemento, campoBase)),
            ["Rate"] = tasa,
            ["Total"] = importe,
            ["IsRetention"] = esRetencion,
        };
        return (nodo, importe);
    }

    private static string NombreDelImpuesto(string? clave)
    {
        if (clave == "001")
        {
            return "ISR";
        }

        if (clave == "003")
        {
            return "IEPS";
        }

        return "IVA";
    }

    private static (JsonObject? Nodo, string? Problema) Pagos20(XElement comprobante, Func<string, string?> uuidEnPac)
    {
        var pagos = comprobante.Element(Cfdi + "Complemento")?.Element(Pagos + "Pagos")?.Elements(Pagos + "Pago").ToList() ?? [];
        if (pagos.Count == 0)
        {
            return (null, "El CFDI de pago no trae el complemento de pagos 2.0.");
        }

        var lista = new JsonArray();
        foreach (var pago in pagos)
        {
            var nodo = new JsonObject
            {
                ["Date"] = Atributo(pago, "FechaPago"),
                ["PaymentForm"] = Atributo(pago, "FormaDePagoP"),
                ["Currency"] = Atributo(pago, "MonedaP"),
                ["Amount"] = Numero(Atributo(pago, "Monto")),
            };
            AgregarTexto(nodo, "OperationNumber", Atributo(pago, "NumOperacion"));
            if (Atributo(pago, "MonedaP") is { } monedaPago && monedaPago != "MXN")
            {
                AgregarNumero(nodo, "ExchangeRate", Atributo(pago, "TipoCambioP"));
            }

            var documentos = new JsonArray();
            foreach (var relacionado in pago.Elements(Pagos + "DoctoRelacionado"))
            {
                var uuidOrigen = Atributo(relacionado, "IdDocumento") ?? string.Empty;
                var uuidPac = uuidEnPac(uuidOrigen);
                if (uuidPac is null)
                {
                    return (null, $"La factura pagada {uuidOrigen} no está timbrada en el PAC de pruebas; timbre primero esa factura.");
                }

                documentos.Add(DocumentoPagado(relacionado, uuidPac));
            }

            nodo["RelatedDocuments"] = documentos;
            lista.Add(nodo);
        }

        return (new JsonObject { ["Payments"] = lista }, null);
    }

    private static JsonObject DocumentoPagado(XElement relacionado, string uuidPac)
    {
        var documento = new JsonObject
        {
            ["Uuid"] = uuidPac,
            ["Currency"] = Atributo(relacionado, "MonedaDR"),
            ["PartialityNumber"] = (int)Numero(Atributo(relacionado, "NumParcialidad")),
            ["PreviousBalanceAmount"] = Numero(Atributo(relacionado, "ImpSaldoAnt")),
            ["AmountPaid"] = Numero(Atributo(relacionado, "ImpPagado")),
            ["ImpSaldoInsoluto"] = Numero(Atributo(relacionado, "ImpSaldoInsoluto")),
            ["TaxObject"] = Atributo(relacionado, "ObjetoImpDR"),
        };
        AgregarTexto(documento, "Serie", Atributo(relacionado, "Serie"));
        AgregarTexto(documento, "Folio", Atributo(relacionado, "Folio"));
        AgregarNumero(documento, "EquivalenceDocRel", Atributo(relacionado, "EquivalenciaDR"));

        var impuestos = relacionado.Element(Pagos + "ImpuestosDR");
        var traslados = impuestos?.Element(Pagos + "TrasladosDR")?.Elements(Pagos + "TrasladoDR") ?? [];
        var retenciones = impuestos?.Element(Pagos + "RetencionesDR")?.Elements(Pagos + "RetencionDR") ?? [];
        var lista = new JsonArray();
        foreach (var traslado in traslados)
        {
            lista.Add(Impuesto(traslado, "BaseDR", "ImpuestoDR", "TipoFactorDR", "TasaOCuotaDR", "ImporteDR", false).Nodo);
        }

        foreach (var retencion in retenciones)
        {
            lista.Add(Impuesto(retencion, "BaseDR", "ImpuestoDR", "TipoFactorDR", "TasaOCuotaDR", "ImporteDR", true).Nodo);
        }

        if (lista.Count > 0)
        {
            documento["Taxes"] = lista;
        }

        return documento;
    }

    private static string? Atributo(XElement elemento, string nombre) => elemento.Attribute(nombre)?.Value;

    private static decimal Numero(string? texto)
    {
        if (decimal.TryParse(texto, NumberStyles.Number, CultureInfo.InvariantCulture, out var numero))
        {
            return numero;
        }

        return 0;
    }

    private static void AgregarTexto(JsonObject nodo, string nombre, string? valor)
    {
        if (!string.IsNullOrWhiteSpace(valor))
        {
            nodo[nombre] = valor;
        }
    }

    private static void AgregarNumero(JsonObject nodo, string nombre, string? valor)
    {
        if (decimal.TryParse(valor, NumberStyles.Number, CultureInfo.InvariantCulture, out var numero))
        {
            nodo[nombre] = numero;
        }
    }

    private static CfdiTraducido Rechazo(string problema) => new(null, problema);
}
