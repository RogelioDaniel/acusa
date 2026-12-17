using System.Globalization;
using Acusa.Sdk.Application.Documentos;

namespace Acusa.Sdk.Integration.Contpaqi;

/// <summary>Movimiento leído del SDK con el id de su producto, que después se traduce a código.</summary>
internal sealed record MovimientoLeido(int IdProducto, Movimiento Movimiento);

/// <summary>
/// Recorre los movimientos de un documento con <c>fPosPrimerMovimiento</c> y <c>fPosSiguienteMovimiento</c>, ya filtrados con
/// <c>fSetFiltroMovimiento</c>. Lee sin traza, como los catálogos.
/// </summary>
internal static class RecorridoDeMovimientos
{
    public const int LimiteMovimientos = RecorridoDeCatalogo.LimiteRegistros;

    /// <summary>
    /// Los movimientos cuyo CIDDOCUMENTO es <paramref name="idDocumento"/>, ordenados por CNUMEROMOVIMIENTO. Se detiene cuando
    /// <paramref name="siguiente"/> devuelve un código distinto de 0, cuando <paramref name="finDelArchivo"/> no es 0, cuando el
    /// movimiento ya salió antes (al final el SDK puede quedarse en el mismo registro) o al llegar al límite.
    /// </summary>
    /// <param name="primero">fPosPrimerMovimiento; 0 si se posicionó.</param>
    /// <param name="siguiente">fPosSiguienteMovimiento; 0 si avanzó.</param>
    /// <param name="finDelArchivo">fPosMovimientoEOF; distinto de 0 al final.</param>
    /// <param name="leer">fLeeDatoMovimiento del movimiento actual; vacío si el campo no se pudo leer.</param>
    public static IReadOnlyList<MovimientoLeido> DelDocumento(
        int idDocumento, Func<int> primero, Func<int> siguiente, Func<int> finDelArchivo, Func<string, string> leer)
    {
        var movimientos = new List<MovimientoLeido>();
        var vistos = new HashSet<int>();
        var resultado = primero();
        while (resultado == 0 && vistos.Count < LimiteMovimientos)
        {
            var idMovimiento = Entero(leer("CIDMOVIMIENTO"));
            if (!vistos.Add(idMovimiento))
            {
                break;
            }

            if (idMovimiento > 0 && Entero(leer("CIDDOCUMENTO")) == idDocumento)
            {
                movimientos.Add(Leido(leer));
            }

            resultado = siguiente();
            if (resultado == 0 && finDelArchivo() != 0)
            {
                break;
            }
        }

        return movimientos.OrderBy(leido => leido.Movimiento.Numero).ThenBy(leido => leido.Movimiento.Id).ToList();
    }

    /// <summary>El movimiento en el que está posicionado el SDK. El código del producto queda vacío.</summary>
    public static MovimientoLeido Leido(Func<string, string> leer)
    {
        var observaciones = leer(DatosDelMovimiento.CampoObservaciones).Trim();
        string? observacionesLeidas = null;
        if (observaciones.Length > 0)
        {
            observacionesLeidas = observaciones;
        }

        var movimiento = new Movimiento(
            Id: Entero(leer("CIDMOVIMIENTO")),
            Numero: (int)Decimal(leer("CNUMEROMOVIMIENTO")),
            ProductoCodigo: string.Empty,
            Unidades: Decimal(leer("CUNIDADES")),
            Precio: Decimal(leer("CPRECIO")),
            Neto: Decimal(leer("CNETO")),
            Descuento: Decimal(leer("CDESCUENTO1")),
            IvaPorcentaje: Decimal(leer("CPORCENTAJEIMPUESTO1")),
            Iva: Decimal(leer("CIMPUESTO1")),
            IepsPorcentaje: Decimal(leer("CPORCENTAJEIMPUESTO2")),
            Ieps: Decimal(leer("CIMPUESTO2")),
            RetencionIvaPorcentaje: Decimal(leer("CPORCENTAJERETENCION2")),
            RetencionIva: Decimal(leer("CRETENCION2")),
            Total: Decimal(leer("CTOTAL")),
            Observaciones: observacionesLeidas);
        return new MovimientoLeido(Entero(leer("CIDPRODUCTO")), movimiento);
    }

    private static int Entero(string texto) =>
        (int)Decimal(texto);

    private static decimal Decimal(string texto)
    {
        if (decimal.TryParse(texto, NumberStyles.Number, CultureInfo.InvariantCulture, out var numero))
        {
            return numero;
        }

        return 0m;
    }
}
