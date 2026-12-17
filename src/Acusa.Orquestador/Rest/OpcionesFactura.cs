using System.Globalization;
using System.Text.Json.Nodes;

namespace Acusa.Orquestador.Rest;

public sealed record OpcionesFactura(int IdMoneda, decimal? TipoCambio, string? MetodoPago, string? TipoRelacion, IReadOnlyList<string> UuidsRelacionados)
{
    public const int MonedaPesos = 1;
    public const int MaximoUuids = 50;

    public const string UnaExhibicion = "PUE";
    public const string Parcialidades = "PPD";
    private const string FormaPagoPorDefinir = "99";

    private static readonly HashSet<string> s_tiposRelacion = ["01", "02", "03", "04", "05", "06", "07"];

    public bool EnPesos => IdMoneda == MonedaPesos;

    public bool Presentes => !EnPesos || MetodoPago is not null || TipoRelacion is not null;

    public static OpcionesFactura Leer(JsonObject cuerpo, List<string> errores)
    {
        var (idMoneda, tipoCambio) = LeerMoneda(cuerpo, errores);
        var metodoPago = LeerMetodoPago(cuerpo, errores);
        var (tipoRelacion, uuids) = LeerRelacion(cuerpo, errores);
        return new OpcionesFactura(idMoneda, tipoCambio, metodoPago, tipoRelacion, uuids);
    }

    public static (int IdMoneda, decimal? TipoCambio) LeerMoneda(JsonObject cuerpo, List<string> errores)
    {
        var idMoneda = MonedaPesos;
        if (Texto(cuerpo["idMoneda"]) is { Length: > 0 } monedaPedida
            && (!int.TryParse(monedaPedida, NumberStyles.None, CultureInfo.InvariantCulture, out idMoneda) || idMoneda < MonedaPesos))
        {
            errores.Add("idMoneda debe ser el número de la moneda en CONTPAQi Comercial (1 son pesos)");
            return (MonedaPesos, null);
        }

        decimal? tipoCambio = null;
        if (Texto(cuerpo["tipoCambio"]) is { Length: > 0 } cambioPedido)
        {
            if (!decimal.TryParse(cambioPedido, NumberStyles.Number, CultureInfo.InvariantCulture, out var cambio) || cambio <= 0)
            {
                errores.Add("tipoCambio debe ser mayor que 0");
                return (idMoneda, null);
            }

            tipoCambio = cambio;
        }

        if (idMoneda != MonedaPesos && tipoCambio is null)
        {
            errores.Add("tipoCambio es obligatorio cuando idMoneda no es 1");
        }

        if (idMoneda == MonedaPesos && tipoCambio is not null and not 1m)
        {
            errores.Add("tipoCambio solo se envía con una moneda distinta de pesos (idMoneda distinto de 1)");
        }

        return (idMoneda, tipoCambio);
    }

    public static bool TipoRelacionValido(string? tipo) => tipo is not null && s_tiposRelacion.Contains(tipo);

    public void Agregar(JsonObject datos)
    {
        AgregarMoneda(datos, IdMoneda, TipoCambio);
        if (MetodoPago is not null)
        {
            datos["metodoPago"] = MetodoPago;
        }

        if (TipoRelacion is not null)
        {
            datos["relacion"] = new JsonObject
            {
                ["tipo"] = TipoRelacion,
                ["uuids"] = new JsonArray(UuidsRelacionados.Select(uuid => (JsonNode)uuid).ToArray()),
            };
        }
    }

    public static void AgregarMoneda(JsonObject datos, int idMoneda, decimal? tipoCambio)
    {
        if (idMoneda == MonedaPesos)
        {
            return;
        }

        datos["idMoneda"] = idMoneda;
        datos["tipoCambio"] = tipoCambio;
    }

    /// <summary>PUE o PPD, en mayúsculas, revisado contra la forma de pago del mismo cuerpo; <c>null</c> si no viene.</summary>
    public static string? LeerMetodoPago(JsonObject cuerpo, List<string> errores)
    {
        var metodoPago = Texto(cuerpo["metodoPago"])?.Trim().ToUpperInvariant();
        if (string.IsNullOrEmpty(metodoPago))
        {
            return null;
        }

        var formaPago = Texto(cuerpo["formaPago"]);
        if (metodoPago is not (UnaExhibicion or Parcialidades))
        {
            errores.Add("metodoPago debe ser PUE o PPD");
        }

        if (metodoPago == Parcialidades && formaPago != FormaPagoPorDefinir)
        {
            errores.Add("Con metodoPago PPD la forma de pago es 99 (por definir)");
        }

        if (metodoPago == UnaExhibicion && formaPago == FormaPagoPorDefinir)
        {
            errores.Add("Con metodoPago PUE la forma de pago no puede ser 99 (por definir)");
        }

        return metodoPago;
    }

    private static (string? Tipo, IReadOnlyList<string> Uuids) LeerRelacion(JsonObject cuerpo, List<string> errores)
    {
        if (cuerpo["relacion"] is not { } nodo)
        {
            return (null, []);
        }

        if (nodo is not JsonObject relacion)
        {
            errores.Add("relacion debe traer tipo y uuids");
            return (null, []);
        }

        var tipo = Texto(relacion["tipo"])?.Trim();
        if (!TipoRelacionValido(tipo))
        {
            errores.Add("relacion.tipo es una clave del SAT de 01 a 07 (04 para sustituir un CFDI)");
        }

        var elementos = relacion["uuids"] as JsonArray ?? [];
        var uuids = elementos.Select(elemento => Texto(elemento)?.Trim().ToUpperInvariant() ?? string.Empty).Distinct().ToList();
        if (uuids.Count is 0 or > MaximoUuids)
        {
            errores.Add($"relacion.uuids lleva entre 1 y {MaximoUuids} UUID");
        }

        errores.AddRange(uuids.Where(uuid => !Guid.TryParseExact(uuid, "D", out _)).Select(uuid => $"relacion.uuids: {uuid} no es un UUID"));
        return (tipo, uuids);
    }

    private static string? Texto(JsonNode? nodo) => nodo?.ToString();
}
