using System.Globalization;
using System.Text;
using Acusa.Sdk.Application.Clientes;
using Acusa.Sdk.Application.Documentos;
using Acusa.Sdk.Integration.Contpaqi.Native;

namespace Acusa.Sdk.Integration.Contpaqi;

public sealed partial class DocumentoGatewayContpaqi
{
    private const int MonedaPesos = 1;
    private const string CampoParcialidades = "CCANTPARCI";
    private const string ParcialidadUnica = "1";
    private const string VariasParcialidades = "2";
    private const string FormatoFecha = "MM/dd/yyyy";
    private const decimal ToleranciaTipoCambio = 0.0001m;
    private const decimal ToleranciaImporte = 0.005m;
    private const string CampoUsoImpuesto1 = "CUSAIMPUESTO1";
    private const string ImpuestoSinUso = "1";

    private sealed record ProblemaSdk(string Mensaje, int? Codigo = null);

    public Task<ResultadoCrearDocumento> CrearAbonoAsync(NuevoAbono abono, CancellationToken ct) =>
        sesion.EjecutarAsync(() => Liberando(() => CrearAbono(abono)));

    private ResultadoCrearDocumento CrearAbono(NuevoAbono abono)
    {
        var cliente = traza.Llamar($"fBuscaCteProv('{abono.ClienteCodigo}')", () => SdkNative.fBuscaCteProv(abono.ClienteCodigo));
        if (cliente != 0)
        {
            return Invalido($"No existe el cliente {abono.ClienteCodigo}.", cliente);
        }

        var concepto = traza.Llamar($"fBuscaConceptoDocto('{abono.Concepto}')", () => SdkNative.fBuscaConceptoDocto(abono.Concepto));
        if (concepto != 0)
        {
            return Invalido($"No existe el concepto {abono.Concepto}.", concepto);
        }

        var neto = ImporteConImpuesto.NetoParaTotal(abono.Importe, PorcentajeIvaDelConcepto());
        var serie = new StringBuilder(abono.Serie ?? string.Empty, 64);
        double folio = 0;
        var siguiente = traza.Llamar(
            $"fSiguienteFolio('{abono.Concepto}','{abono.Serie}')",
            () => SdkNative.fSiguienteFolio(abono.Concepto, serie, ref folio),
            valor: () => $"{serie} {folio}");
        if (siguiente != 0)
        {
            return Error("fSiguienteFolio", siguiente);
        }

        var fecha = (abono.Fecha?.ToDateTime(TimeOnly.MinValue) ?? DateTime.Now).ToString(FormatoFecha, CultureInfo.InvariantCulture);
        var estructura = new TDocumento
        {
            aCodConcepto = abono.Concepto,
            aSerie = serie.ToString().Trim(),
            aFolio = folio,
            aFecha = fecha,
            aCodigoCteProv = abono.ClienteCodigo,
            aReferencia = abono.Referencia,
            aNumMoneda = abono.IdMoneda,
            aTipoCambio = (double)abono.TipoCambio,
            aImporte = (double)neto,
            aSistemaOrigen = Sistema,
        };
        var alta = traza.Llamar(
            $"fAltaDocumentoCargoAbono('{abono.Concepto}','{serie}',{folio},'{abono.ClienteCodigo}',{neto})",
            () => SdkNative.fAltaDocumentoCargoAbono(ref estructura));
        if (alta != 0)
        {
            return Error("fAltaDocumentoCargoAbono", alta);
        }

        var serieDelAbono = (estructura.aSerie ?? string.Empty).Trim();
        var folioDelAbono = estructura.aFolio;
        if (!UbicarAbono(abono, serieDelAbono, folioDelAbono, out var id))
        {
            return new ResultadoCrearDocumento(
                TipoResultadoCrear.ErrorSdk,
                Mensaje: $"CONTPAQi Comercial dio de alta el abono {abono.Concepto} {serieDelAbono} {folioDelAbono} sin error, pero no se pudo comprobar. No se aplicó a ninguna factura; revíselo en Comercial antes de reintentar.");
        }

        var problema = TotalDistintoAlPedido(abono)
            ?? AsignarDatosDelAbono(abono)
            ?? Saldar(abono, serieDelAbono, folioDelAbono, fecha);
        if (problema is null && abono.RelacionConFacturas() is { } relacion)
        {
            problema = Relacionar(id, relacion);
        }

        if (problema is not null)
        {
            return RechazoConDocumentoIncompleto(id, problema);
        }

        var lectura = traza.Llamar($"fBuscarIdDocumento({id})", () => SdkNative.fBuscarIdDocumento(id));
        if (lectura != 0)
        {
            return new ResultadoCrearDocumento(
                TipoResultadoCrear.ErrorSdk,
                Mensaje: $"El abono {id} se guardó sin error, pero no se pudo leer: fBuscarIdDocumento = {lectura}: {SdkNative.Mensaje(lectura)}",
                CodigoSdk: lectura);
        }

        return new ResultadoCrearDocumento(TipoResultadoCrear.Creado, Leer());
    }

    private bool UbicarAbono(NuevoAbono abono, string serie, double folio, out int idDocumento)
    {
        idDocumento = 0;
        var textoFolio = ((long)folio).ToString(CultureInfo.InvariantCulture);
        var busqueda = traza.Llamar(
            $"fBuscarDocumento('{abono.Concepto}','{serie}','{textoFolio}')",
            () => SdkNative.fBuscarDocumento(abono.Concepto, serie, textoFolio));
        if (busqueda != 0)
        {
            return false;
        }

        var referencia = Campo("CREFERENCIA").Trim();
        var mismoConcepto = string.Equals(Campo("CCODIGOCONCEPTO").Trim(), abono.Concepto, StringComparison.OrdinalIgnoreCase);
        var mismaReferencia = referencia.Length == 0 || string.Equals(referencia, abono.Referencia, StringComparison.OrdinalIgnoreCase);
        if (!mismoConcepto || !mismaReferencia || (long)Decimal(Campo("CFOLIO")) != (long)folio)
        {
            return false;
        }

        idDocumento = Entero(Campo("CIDDOCUMENTO"));
        return idDocumento > 0;
    }

    private decimal PorcentajeIvaDelConcepto()
    {
        var usoDelImpuesto = DatoDelConcepto(CampoUsoImpuesto1);
        if (usoDelImpuesto.Length == 0 || usoDelImpuesto == ImpuestoSinUso)
        {
            return 0m;
        }

        var idConcepto = (int)Decimal(DatoDelConcepto("CIDCONCEPTODOCUMENTO"));
        var idCliente = new StringBuilder(64);
        traza.Llamar(
            "fLeeDatoCteProv('CIDCLIENTEPROVEEDOR')",
            () => SdkNative.fLeeDatoCteProv("CIDCLIENTEPROVEEDOR", idCliente, idCliente.Capacity),
            valor: () => idCliente.ToString().Trim());
        double porcentaje = 0;
        var lectura = traza.Llamar(
            $"fRegresPorcentajeImpuesto({idConcepto},{idCliente.ToString().Trim()},0)",
            () => SdkNative.fRegresPorcentajeImpuesto(idConcepto, (int)Decimal(idCliente.ToString().Trim()), 0, ref porcentaje),
            valor: () => porcentaje.ToString(CultureInfo.InvariantCulture));
        if (lectura != 0)
        {
            return 0m;
        }

        return (decimal)porcentaje;
    }

    private string DatoDelConcepto(string campo)
    {
        var valor = new StringBuilder(64);
        var lectura = traza.Llamar(
            $"fLeeDatoConceptoDocto('{campo}')",
            () => SdkNative.fLeeDatoConceptoDocto(campo, valor, valor.Capacity),
            valor: () => valor.ToString().Trim());
        if (lectura != 0)
        {
            return string.Empty;
        }

        return valor.ToString().Trim();
    }

    private ProblemaSdk? TotalDistintoAlPedido(NuevoAbono abono)
    {
        var totalGuardado = Decimal(Campo("CTOTAL"));
        var diferencia = totalGuardado - abono.Importe;
        if (diferencia > -ToleranciaImporte && diferencia < ImporteConImpuesto.Centavo + ToleranciaImporte)
        {
            return null;
        }

        return new ProblemaSdk(
            $"CONTPAQi Comercial calculó un total de {totalGuardado.ToString(CultureInfo.InvariantCulture)} para el documento y se pidió {abono.Importe.ToString(CultureInfo.InvariantCulture)}. Revise los impuestos del concepto {abono.Concepto} en Comercial.");
    }

    private ProblemaSdk? AsignarDatosDelAbono(NuevoAbono abono)
    {
        var edicion = traza.Llamar("fEditarDocumento()", SdkNative.fEditarDocumento);
        if (edicion != 0)
        {
            return Problema("fEditarDocumento", edicion);
        }

        var referencia = traza.Llamar($"fSetDatoDocumento('CREFERENCIA','{abono.Referencia}')", () => SdkNative.fSetDatoDocumento("CREFERENCIA", abono.Referencia));
        if (referencia != 0)
        {
            return Problema("fSetDatoDocumento(CREFERENCIA)", referencia);
        }

        if (abono.FormaPago is { } formaPago)
        {
            var asignacion = traza.Llamar($"fSetDatoDocumento('{CampoFormaPago}','{formaPago}')", () => SdkNative.fSetDatoDocumento(CampoFormaPago, formaPago));
            if (asignacion != 0)
            {
                return Problema($"fSetDatoDocumento({CampoFormaPago})", asignacion);
            }
        }

        var guardado = traza.Llamar("fGuardaDocumento()", SdkNative.fGuardaDocumento);
        if (guardado != 0)
        {
            return Problema("fGuardaDocumento", guardado);
        }

        return null;
    }

    private ProblemaSdk? Saldar(NuevoAbono abono, string serieDelAbono, double folioDelAbono, string fecha)
    {
        foreach (var factura in abono.Facturas)
        {
            var saldado = traza.Llamar(
                $"fSaldarDocumento_Param('{factura}','{abono.Concepto} {serieDelAbono} {folioDelAbono}',{factura.Importe})",
                () => SdkNative.fSaldarDocumento_Param(
                    factura.Concepto, factura.Serie ?? string.Empty, factura.Folio,
                    abono.Concepto, serieDelAbono, folioDelAbono,
                    (double)factura.Importe, abono.IdMoneda, fecha));
            if (saldado != 0)
            {
                return Problema($"fSaldarDocumento_Param (factura {factura})", saldado);
            }
        }

        return null;
    }

    private ProblemaSdk? Relacionar(int idDocumento, RelacionCfdi relacion)
    {
        var busqueda = traza.Llamar($"fBuscarIdDocumento({idDocumento})", () => SdkNative.fBuscarIdDocumento(idDocumento));
        if (busqueda != 0)
        {
            return Problema("fBuscarIdDocumento", busqueda);
        }

        var concepto = Campo("CCODIGOCONCEPTO");
        var serie = Campo("CSERIEDOCUMENTO");
        var folio = ((long)Decimal(Campo("CFOLIO"))).ToString(CultureInfo.InvariantCulture);
        try
        {
            foreach (var uuid in relacion.Uuids)
            {
                var resultado = traza.Llamar(
                    $"fAgregarRelacionCFDI2('{concepto}','{serie}','{folio}','{relacion.Tipo}','{uuid}')",
                    () => SdkNative.fAgregarRelacionCFDI2(concepto, serie, folio, relacion.Tipo, uuid));
                if (resultado != 0)
                {
                    return Problema("fAgregarRelacionCFDI2", resultado);
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
            return new ProblemaSdk("Esta versión de CONTPAQi Comercial no tiene la función fAgregarRelacionCFDI2; actualice Comercial para relacionar CFDI.");
        }

        return null;
    }

    private static string? DiferenciaConLoPedido(NuevoDocumento pedido, Documento guardado)
    {
        if (pedido.IdMoneda != MonedaPesos && guardado.IdMoneda != pedido.IdMoneda)
        {
            return $"Se pidió la moneda {pedido.IdMoneda} y CONTPAQi Comercial guardó la moneda {guardado.IdMoneda}. Revise que el concepto y el cliente permitan esa moneda.";
        }

        if (pedido.IdMoneda != MonedaPesos && Math.Abs(guardado.TipoCambio - pedido.TipoCambio) > ToleranciaTipoCambio)
        {
            return $"Se pidió el tipo de cambio {pedido.TipoCambio} y CONTPAQi Comercial guardó {guardado.TipoCambio}.";
        }

        if (pedido.MetodoPago is { } metodoPago && guardado.MetodoPago != metodoPago)
        {
            return $"Se pidió el método de pago {metodoPago} y CONTPAQi Comercial no lo guardó.";
        }

        return null;
    }

    private static string ParcialidadesDe(string metodoPago)
    {
        if (metodoPago == MetodosPago.Parcialidades)
        {
            return VariasParcialidades;
        }

        return ParcialidadUnica;
    }

    private static string? MetodoDe(string parcialidades)
    {
        var cantidad = Decimal(parcialidades);
        if (cantidad == 1m)
        {
            return MetodosPago.UnaExhibicion;
        }

        if (cantidad > 1m)
        {
            return MetodosPago.Parcialidades;
        }

        return null;
    }

    private static ProblemaSdk Problema(string funcion, int codigo) =>
        new($"{funcion} = {codigo}: {SdkNative.Mensaje(codigo)}", codigo);

    private ResultadoCrearDocumento RechazoConDocumentoIncompleto(int idDocumento, ProblemaSdk problema)
    {
        Cancelar();
        var situacionDelDocumento = CancelarDocumentoIncompleto(idDocumento);
        return new ResultadoCrearDocumento(
            TipoResultadoCrear.ErrorSdk,
            Mensaje: $"{problema.Mensaje} {situacionDelDocumento}",
            CodigoSdk: problema.Codigo);
    }
}
